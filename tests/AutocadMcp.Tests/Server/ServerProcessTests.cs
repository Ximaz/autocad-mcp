using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit;

namespace AutocadMcp.Tests.Server;

/// <summary>Starts the real server and talks to it like a client. TST-02 adds a fake AutoCAD.</summary>
public sealed class ServerProcessTests : IDisposable
{
    private const int LimitMs = 60_000;
    private const string Secret = "SECRET";

    private const string ModernParams =
        """
        {"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"test","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}}
        """;

    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(2);

    private readonly string parent = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;
    private readonly string startFolder;
    private readonly string logs;

    public ServerProcessTests()
    {
        startFolder = Directory.CreateDirectory(Path.Combine(parent, "project")).FullName;
        logs = Path.Combine(parent, "logs");
    }

    public void Dispose() => Directory.Delete(parent, recursive: true);

    [Fact(Timeout = LimitMs)]
    public async Task A_modern_client_discovers_the_server_and_lists_its_tools()
    {
        using var server = Start();

        var discovered = await AskAsync(
            server, 1, """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":""" + ModernParams + "}", TestContext.Current.CancellationToken);
        var listed = await AskAsync(
            server, 2, """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":""" + ModernParams + "}", TestContext.Current.CancellationToken);

        Assert.Contains("2026-07-28", discovered.GetProperty("supportedVersions").EnumerateArray().Select(v => v.GetString()));
        Assert.True(discovered.GetProperty("capabilities").TryGetProperty("tools", out _));
        AssertIsOurServer(discovered.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo"));
        Assert.Equal("get_drawing_info", Assert.Single(listed.GetProperty("tools").EnumerateArray()).GetProperty("name").GetString());
        await CloseAsync(server, TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_legacy_client_connects_and_lists_the_tools()
    {
        using var server = Start();

        var initialized = await AskAsync(server, 1, Initialize, TestContext.Current.CancellationToken);
        await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        var listed = await AskAsync(
            server, 2, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", TestContext.Current.CancellationToken);

        Assert.Equal("2025-06-18", initialized.GetProperty("protocolVersion").GetString());
        AssertIsOurServer(initialized.GetProperty("serverInfo"));
        Assert.Equal("get_drawing_info", Assert.Single(listed.GetProperty("tools").EnumerateArray()).GetProperty("name").GetString());
        await CloseAsync(server, TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Nothing_outside_can_make_the_server_log_message_content_or_write_it_to_stdout()
    {
        // With .NET's usual settings, each of these would log whole messages, on stdout.
        const string Settings =
            """{"Logging":{"LogLevel":{"Default":"Trace"},"Console":{"LogToStandardErrorThreshold":"None"}}}""";
        await File.WriteAllTextAsync(
            Path.Combine(startFolder, "appsettings.json"), Settings, TestContext.Current.CancellationToken);
        using var server = Start(("Logging__LogLevel__Default", "Trace"), ("DOTNET_Logging__LogLevel__Default", "Trace"));
        var errors = server.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);

        await server.StandardInput.WriteLineAsync($"{Secret} is not JSON");
        await server.StandardInput.WriteLineAsync($$"""{"jsonrpc":"2.0","{{Secret}}":1}""");
        await AskAsync(server, 1, Initialize, TestContext.Current.CancellationToken);
        await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await AskAsync(
            server,
            2,
            $$$$"""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"unknown","arguments":{"text":"{{{{Secret}}}}"}}}""",
            TestContext.Current.CancellationToken,
            isError: true);
        await CloseAsync(server, TestContext.Current.CancellationToken);

        var file = Assert.Single(Directory.GetFiles(logs));
        Assert.StartsWith("server-", Path.GetFileName(file), StringComparison.Ordinal);
        Assert.EndsWith($"-{server.Id}.log", file, StringComparison.Ordinal);
        var log = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
        Assert.Contains(" Server 0.", log, StringComparison.Ordinal);
        Assert.Contains("'tools/call'", log, StringComparison.Ordinal);
        Assert.Contains("Stopped.", log, StringComparison.Ordinal);
        Assert.Contains("JsonException", log, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, log, StringComparison.Ordinal);
        Assert.Contains("'tools/call'", await errors, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, await errors, StringComparison.Ordinal);

        // The SDK logs the unknown tool's exception. Its message stands for a secret one.
        foreach (var text in new[] { log, await errors })
        {
            Assert.Contains("ModelContextProtocol.McpProtocolException" + Environment.NewLine, text, StringComparison.Ordinal);
            Assert.DoesNotContain("Unknown tool:", text, StringComparison.Ordinal);
        }
        Assert.Equal(["appsettings.json"], Directory.GetFileSystemEntries(startFolder).Select(Path.GetFileName));
    }

    [Fact(Timeout = LimitMs)]
    public async Task It_exits_even_if_its_input_is_closed_at_once()
    {
        using var server = Start();

        server.StandardInput.Close();
        Assert.Equal("", await server.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken));
        await server.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, server.ExitCode);
    }

    private static string Initialize =>
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""";

    private static void AssertIsOurServer(JsonElement info)
    {
        Assert.Equal("autocad-mcp", info.GetProperty("name").GetString());
        Assert.Matches(@"^\d+\.\d+\.\d+(-[\w.]+)?$", info.GetProperty("version").GetString());
    }

    // Every line on stdout must be a JSON-RPC message.
    private static JsonElement Parse(string line)
    {
        var message = JsonSerializer.Deserialize<JsonElement>(line);
        Assert.Equal("2.0", message.GetProperty("jsonrpc").GetString());
        return message;
    }

    private static async Task<JsonElement> AskAsync(
        Process server, int id, string message, CancellationToken cancellationToken, bool isError = false)
    {
        await server.StandardInput.WriteLineAsync(message.AsMemory(), cancellationToken);
        await server.StandardInput.FlushAsync(cancellationToken);
        while (true)
        {
            var line = await server.StandardOutput.ReadLineAsync(cancellationToken);
            Assert.NotNull(line);
            var answer = Parse(line);
            if (answer.TryGetProperty("id", out var answered) && answered.GetInt32() == id)
            {
                return answer.GetProperty(isError ? "error" : "result");
            }
        }
    }

    private static async Task CloseAsync(Process server, CancellationToken cancellationToken)
    {
        var time = Stopwatch.StartNew();
        server.StandardInput.Close();
        await server.WaitForExitAsync(cancellationToken);

        Assert.True(time.Elapsed < ExitLimit, $"It exited after {time.Elapsed}.");
        Assert.Equal(0, server.ExitCode);
        while (await server.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            Parse(line);
        }
    }

    private Process Start(params (string Name, string Value)[] variables)
    {
        var start = new ProcessStartInfo(
            Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "AutocadMcp.Server.exe" : "AutocadMcp.Server"))
        {
            WorkingDirectory = startFolder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        start.Environment["AUTOCAD_MCP_LOG_DIR"] = logs;

        // The same .NET as the tests, which can be newer than .NET 10 outside CI.
        start.Environment["DOTNET_ROOT"] = Path.GetFullPath(
            Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        if (Environment.Version.Major != 10)
        {
            start.Environment["DOTNET_ROLL_FORWARD"] = "Major";
        }

        foreach (var (name, value) in variables)
        {
            start.Environment[name] = value;
        }

        return Process.Start(start)!;
    }
}
