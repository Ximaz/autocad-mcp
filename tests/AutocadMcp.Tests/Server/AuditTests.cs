using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using AutocadMcp.Server;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

// SRV-08. A file where the audit folder should be makes it unwritable, on every system.
public sealed class AuditTests : IDisposable
{
    private const int LimitMs = 60_000;
    private const string Missing = "This call isn't fully recorded in the audit log. The audit log can't be written in ";

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;
    private readonly AuditTools tools = new();

    private string AuditFolder => Path.Combine(folder, "audit");

    public void Dispose() => TestFolder.Delete(folder);

    /// <summary>The lines of all the audit files in the folder.</summary>
    internal static List<JsonNode> ReadAudit(string auditFolder) =>
        [.. Directory.GetFiles(auditFolder, "audit-*.jsonl").SelectMany(File.ReadAllLines).Select(line => JsonNode.Parse(line)!)];

    // 2-byte letters, so that the cut must not split one.
    [Fact(Timeout = LimitMs)]
    public async Task A_call_has_a_started_line_and_a_finished_line()
    {
        var token = TestContext.Current.CancellationToken;
        var arguments = $$"""{"text":"{{new string('é', 1_500)}}"}""";
        await using var server = await StartAsync(new Settings { AuditFolder = AuditFolder }, token);

        var answer = await server.SendAsync(Call(2, "write", arguments), token);

        Assert.Null(answer!["isError"]);
        Assert.Null(answer["structuredContent"]!["warnings"]);
        var file = Path.GetFileName(Assert.Single(Directory.GetFiles(AuditFolder)));
        Assert.Matches($@"^audit-\d{{8}}-{Environment.ProcessId}\.jsonl$", file);
        var lines = ReadAudit(AuditFolder);
        Assert.Equal(2, lines.Count);
        var (started, finished) = (lines[0], lines[1]);
        Assert.All(lines, line => Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", line["time"]!.GetValue<string>()));
        Assert.Equal(("started", "finished"), (started["event"]!.GetValue<string>(), finished["event"]!.GetValue<string>()));
        Assert.Equal(32, started["call"]!.GetValue<string>().Length);
        Assert.Equal(started["call"]!.GetValue<string>(), finished["call"]!.GetValue<string>());
        Assert.All(lines, line => Assert.Equal("write", line["tool"]!.GetValue<string>()));
        Assert.NotEmpty(started["server"]!.GetValue<string>());

        // The whole arguments' size and hash, but only their first 2 KB.
        var whole = Encoding.UTF8.GetBytes(arguments);
        var cut = started["arguments"]!.GetValue<string>();
        Assert.Equal(whole.Length, started["argumentsBytes"]!.GetValue<int>());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(whole)), started["argumentsSha256"]!.GetValue<string>());
        Assert.StartsWith(cut, arguments, StringComparison.Ordinal);
        Assert.Equal(Audit.MaxArgumentBytes - 1, Encoding.UTF8.GetByteCount(cut));

        Assert.Equal("ok", finished["outcome"]!.GetValue<string>());
        Assert.InRange(finished["durationMs"]!.GetValue<long>(), 0, LimitMs);
        Assert.Equal("""{"total":3,"ok":2,"failed":1,"skipped":0}""", finished["items"]!.ToJsonString());

        // No plugin was used.
        Assert.Null(finished["drawings"]);
        Assert.Null(finished["plugin"]);

        // The folder didn't exist before the server started, and that's no problem.
        await server.StopAsync(token);
        Assert.DoesNotContain("audit log", server.ReadLog(), StringComparison.Ordinal);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_an_audit_log_read_tools_run_and_write_tools_follow_the_setting(bool required)
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(AuditFolder, "", token);
        await using var server = await StartAsync(new Settings { AuditFolder = AuditFolder, AuditRequired = required }, token);

        // When it runs, the folder becomes writable: only its "started" line is missing.
        tools.DuringWrite = () => File.Delete(AuditFolder);

        var read = await server.SendAsync(Call(2, "read", "{}"), token);
        var write = await server.SendAsync(Call(3, "write", """{"text":"a"}"""), token);

        Assert.Null(read!["isError"]);
        Assert.StartsWith(Missing + AuditFolder, Assert.Single(Warnings(read)), StringComparison.Ordinal);
        if (required)
        {
            Assert.False(tools.WriteRan);
            Assert.True(write!["isError"]!.GetValue<bool>());
            Assert.Equal("audit_unavailable", write["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
            var text = write["content"]![0]!["text"]!.GetValue<string>();
            Assert.StartsWith($"The audit log can't be written in {AuditFolder}: ", text, StringComparison.Ordinal);
            Assert.EndsWith(
                "To fix this, make the folder writable, or set AUTOCAD_MCP_AUDIT_DIR to a folder that is. "
                + "Nothing was changed. Only the user can fix this, so tell them.",
                text,
                StringComparison.Ordinal);
        }
        else
        {
            Assert.True(tools.WriteRan);
            Assert.Null(write!["isError"]);
            Assert.StartsWith(Missing + AuditFolder, Assert.Single(Warnings(write)), StringComparison.Ordinal);
        }

        // As soon as the folder can be written, so can the log.
        tools.DuringWrite = null;
        if (File.Exists(AuditFolder))
        {
            File.Delete(AuditFolder);
        }

        var again = await server.SendAsync(Call(4, "write", """{"text":"b"}"""), token);
        Assert.Null(again!["isError"]);
        Assert.Null(again["structuredContent"]!["warnings"]);

        // With warn, the first write's "finished" line, and in both cases both lines of the last call.
        Assert.Equal(required ? 2 : 3, ReadAudit(AuditFolder).Count);

        // The problem was also reported at startup.
        await server.StopAsync(token);
        var log = server.ReadLog();
        Assert.Contains($"The audit log can't be written in {AuditFolder}: ", log, StringComparison.Ordinal);
        Assert.Contains(
            required
                ? "Until it can, write tools are refused (AUTOCAD_MCP_AUDIT=required)."
                : "Write tools run without it (AUTOCAD_MCP_AUDIT=warn).",
            log,
            StringComparison.Ordinal);
    }

    // The drawing may already have changed, so the result must still come back.
    [Fact(Timeout = LimitMs)]
    public async Task If_only_the_finished_line_fails_the_result_comes_with_a_warning()
    {
        var token = TestContext.Current.CancellationToken;
        tools.DuringWrite = () => File.SetAttributes(Assert.Single(Directory.GetFiles(AuditFolder)), FileAttributes.ReadOnly);
        await using var server = await StartAsync(new Settings { AuditFolder = AuditFolder }, token);

        var answer = await server.SendAsync(Call(2, "write", """{"text":"a"}"""), token);

        var file = Assert.Single(Directory.GetFiles(AuditFolder));
        File.SetAttributes(file, FileAttributes.Normal);
        Assert.Null(answer!["isError"]);
        Assert.Equal(3, answer["structuredContent"]!["total"]!.GetValue<int>());
        Assert.StartsWith(Missing + AuditFolder, Assert.Single(Warnings(answer)), StringComparison.Ordinal);
        Assert.Equal("started", Assert.Single(ReadAudit(AuditFolder))["event"]!.GetValue<string>());
    }

    [Fact(Timeout = LimitMs)]
    public async Task Audit_files_older_than_the_retention_are_deleted_at_startup()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(AuditFolder);
        var now = DateTime.UtcNow;
        var old = Create("audit-20200101-1.jsonl", now.AddDays(-31));
        var recent = Create("audit-20200102-1.jsonl", now.AddDays(-29));
        var other = Create("notes.txt", now.AddDays(-100));
        await using var server = await StartAsync(new Settings { AuditFolder = AuditFolder, AuditDays = 30 }, token);

        Assert.Empty(await server.StopAsync(token));

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other));

        string Create(string name, DateTime changed)
        {
            var path = Path.Combine(AuditFolder, name);
            File.WriteAllText(path, "");
            File.SetLastWriteTimeUtc(path, changed);
            return path;
        }
    }

    private static string Call(int id, string tool, string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""";

    private static IEnumerable<string> Warnings(JsonNode answer) =>
        answer["structuredContent"]!["warnings"]!.AsArray().Select(warning => warning!.GetValue<string>());

    private async Task<ServerExchange> StartAsync(Settings settings, CancellationToken token)
    {
        var server = new ServerExchange(
            folder,
            builder => builder.WithTools(
                [
                    ToolCatalogue.Tool(typeof(AuditTools), nameof(AuditTools.Read)),
                    ToolCatalogue.Tool(typeof(AuditTools), nameof(AuditTools.Write), tools),
                ]),
            settings: settings);
        await server.SendAsync(ServerExchange.Initialize, token);
        await server.SendAsync(ServerExchange.Initialized, token);
        return server;
    }

    internal sealed record Reading(string Value);

    // One per test, because the tests of a class run at the same time.
    private sealed class AuditTools
    {
        public bool WriteRan { get; private set; }

        public Action? DuringWrite { get; set; }

        [McpServerTool(Name = "read", ReadOnly = true, UseStructuredContent = true)]
        public static Reading Read() => new("read");

        // Like a batch with 3 items: 2 done, 1 failed.
        [McpServerTool(Name = "write", ReadOnly = false, UseStructuredContent = true)]
        public BatchSummary Write(string text)
        {
            WriteRan = true;
            DuringWrite?.Invoke();
            return Results.Summarize(new BatchResult
            {
                Total = 3,
                Ok = 2,
                Skipped = 0,
                Failed = [new ItemError { Index = 1, Code = ErrorCode.NotFound, Message = $"{text.Length} letters." }],
                Created = [],
            });
        }
    }
}
