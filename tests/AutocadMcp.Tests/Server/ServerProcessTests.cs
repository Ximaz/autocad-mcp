using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using AutocadMcp.Server;
using ModelContextProtocol.Client;
using Xunit;

namespace AutocadMcp.Tests.Server;

/// <summary>
/// Starts the real server and talks to it like a client. The fake AutoCAD is the real pipe host
/// with scripted answers, and the server finds it by the real search.
/// </summary>
public sealed class ServerProcessTests : IAsyncDisposable
{
    private const int LimitMs = 60_000;
    private const string Secret = "SECRET";
    private const string WindowsOnly = "AutoCAD's pipes are only searched for on Windows.";
    private const string UseSelected = """{"drawing":"selected"}""";

    private const string ModernParams =
        """
        {"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"test","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}}
        """;

    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(2);

    private readonly string parent = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;
    private readonly string startFolder;
    private readonly string logs;

    // Not a real process: the server only uses it to find the pipe. Each test has its own.
    private readonly int autocadId = RandomNumberGenerator.GetInt32(1_000_000_000, int.MaxValue);
    private PipeHost? plugin;

    public ServerProcessTests()
    {
        startFolder = Directory.CreateDirectory(Path.Combine(parent, "project")).FullName;
        logs = Path.Combine(parent, "logs");
    }

    public async ValueTask DisposeAsync()
    {
        if (plugin is not null)
        {
            await plugin.DisposeAsync();
        }

        TestFolder.Delete(parent);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_SDKs_client_discovers_the_server_without_initialize_and_lists_its_tools()
    {
        var options = new StdioClientTransportOptions
        {
            Command = ServerPath,
            WorkingDirectory = startFolder,
            EnvironmentVariables = new Dictionary<string, string?>(),
        };
        SetVariables(options.EnvironmentVariables, []);
        await using var client = await McpClient.CreateAsync(
            new StdioClientTransport(options), cancellationToken: TestContext.Current.CancellationToken);

        // Only server/discover gives this version: initialize can't.
        Assert.Equal("2026-07-28", client.NegotiatedProtocolVersion);
        Assert.Equal("autocad-mcp", client.ServerInfo?.Name);
        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["create_entities", "delete_entities", "get_drawing_info", "get_entities", "import_blocks", "list_blocks", "list_layers", "manage_layers", "modify_entities", "new_drawing", "open_drawing", "query_entities", "save_drawing", "use_drawing"], tools.Select(tool => tool.Name));
    }

    [Fact(Timeout = LimitMs)]
    public async Task get_drawing_info_finds_AutoCAD_and_gives_its_answer()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip(WindowsOnly);
            return;
        }

        var token = TestContext.Current.CancellationToken;
        StartPlugin(PipeHostTests.Ack, Plugin);
        using var server = await StartLegacyAsync(token, (PipeNames.ProcessIdVariable, AutocadId));

        var chosen = await CallAsync(server, 2, "use_drawing", UseSelected, token);
        var result = await CallAsync(server, 3, "get_drawing_info", "{}", token);

        Assert.Equal(@"C:\Plans\A.dwg", chosen.GetProperty("structuredContent").GetProperty("drawing").GetString());
        Assert.False(result.TryGetProperty("isError", out _));
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse(DrawingInfoTests.Samples["saved"].Json),
            JsonNode.Parse(result.GetProperty("structuredContent").GetRawText())));

        // While it is connected to AutoCAD.
        await CloseAsync(server, token);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_server_connects_to_an_AutoCAD_started_after_it()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip(WindowsOnly);
            return;
        }

        var token = TestContext.Current.CancellationToken;
        using var server = await StartLegacyAsync(token, (PipeNames.ProcessIdVariable, AutocadId));

        Assert.Equal("not_ready", Code(await CallAsync(server, 2, "use_drawing", UseSelected, token)));
        StartPlugin(PipeHostTests.Ack, Plugin);
        Assert.False((await CallAsync(server, 3, "use_drawing", UseSelected, token)).TryGetProperty("isError", out _));

        await CloseAsync(server, token);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_AutoCAD_plugin_with_another_protocol_version_is_refused()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip(WindowsOnly);
            return;
        }

        var token = TestContext.Current.CancellationToken;
        StartPlugin(PipeHostTests.Ack with { ProtocolVersion = Handshake.ProtocolVersion + 1 }, Plugin);
        using var server = await StartLegacyAsync(token, (PipeNames.ProcessIdVariable, AutocadId));

        var result = await CallAsync(server, 2, "use_drawing", UseSelected, token);

        Assert.Equal("version_mismatch", Code(result));
        Assert.Equal(
            $"The server uses protocol version {Handshake.ProtocolVersion}, but the AutoCAD plugin uses version "
            + $"{Handshake.ProtocolVersion + 1}. Install both from the same release. Only the user can fix this, so tell them.",
            Text(result));
        await CloseAsync(server, token);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_AutoCAD_plugin_without_the_tools_method_is_older()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip(WindowsOnly);
            return;
        }

        var token = TestContext.Current.CancellationToken;
        StartPlugin(
            PipeHostTests.Ack,
            (request, _, _) => Task.FromResult(
                Response.Failure(request.Id, ErrorCode.UnknownMethod, $"Unknown method: {request.Method}")));
        using var server = await StartLegacyAsync(token, (PipeNames.ProcessIdVariable, AutocadId));

        var result = await CallAsync(server, 2, "use_drawing", UseSelected, token);

        Assert.Equal("unknown_method", Code(result));
        Assert.Equal(
            "The AutoCAD plugin is older than this server. Ask the user to install both from the same release.",
            Text(result));
        await CloseAsync(server, token);
    }

    // Alone, because the other tests' fake AutoCADs would be found. A real one would be too.
    [Fact(Timeout = LimitMs, DisableParallelization = true)]
    public async Task Without_AutoCAD_a_call_says_so()
    {
        var token = TestContext.Current.CancellationToken;
        using var server = await StartLegacyAsync(token, (PipeNames.ProcessIdVariable, null));

        var result = await CallAsync(server, 2, "use_drawing", UseSelected, token);

        Assert.Equal("not_ready", Code(result));
        Assert.Equal(
            (OperatingSystem.IsWindows()
                ? "AutoCAD is not running, or the autocad-mcp plugin is not loaded. Start AutoCAD 2026 and try again."
                : "AutoCAD 2026 only runs on Windows.")
            + " Only the user can fix this, so tell them.",
            Text(result));
        await CloseAsync(server, token);
    }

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
        Assert.Equal(
            ["create_entities", "delete_entities", "get_drawing_info", "get_entities", "import_blocks", "list_blocks", "list_layers", "manage_layers", "modify_entities", "new_drawing", "open_drawing", "query_entities", "save_drawing", "use_drawing"],
            listed.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()));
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
        Assert.Equal(
            ["create_entities", "delete_entities", "get_drawing_info", "get_entities", "import_blocks", "list_blocks", "list_layers", "manage_layers", "modify_entities", "new_drawing", "open_drawing", "query_entities", "save_drawing", "use_drawing"],
            listed.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()));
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

    // A file where the audit folder should be (SRV-08). Each call checks the folder again.
    [Fact(Timeout = LimitMs)]
    public async Task An_unwritable_audit_folder_is_reported_on_stderr_and_the_server_keeps_running()
    {
        var token = TestContext.Current.CancellationToken;
        var audit = Path.Combine(parent, "audit");
        await File.WriteAllTextAsync(audit, "", token);
        using var server = Start();
        var errors = server.StandardError.ReadToEndAsync(token);

        AssertIsOurServer((await AskAsync(server, 1, Initialize, token)).GetProperty("serverInfo"));
        server.StandardInput.Close();
        await server.WaitForExitAsync(token);

        Assert.Equal(0, server.ExitCode);
        Assert.Contains($"The audit log can't be written in {audit}: ", await errors, StringComparison.Ordinal);
    }

    // Before anything else: nothing on stdout, and no log.
    [Fact(Timeout = LimitMs)]
    public async Task An_invalid_setting_stops_the_server_at_once_with_exit_code_2()
    {
        var token = TestContext.Current.CancellationToken;
        using var server = Start(("AUTOCAD_MCP_TIMEOUT", "2 minutes"));
        var errors = server.StandardError.ReadToEndAsync(token);

        Assert.Equal("", await server.StandardOutput.ReadToEndAsync(token));
        await server.WaitForExitAsync(token);

        Assert.Equal(2, server.ExitCode);
        Assert.Equal(
            "AUTOCAD_MCP_TIMEOUT is \"2 minutes\", but it must be a whole number of seconds from 1 to 86400. "
            + "The autocad-mcp server did not start.",
            (await errors).TrimEnd());
        Assert.False(Directory.Exists(logs));
    }

    private static string ServerPath =>
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "AutocadMcp.Server.exe" : "AutocadMcp.Server");

    private string AutocadId => autocadId.ToString(CultureInfo.InvariantCulture);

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

    private static Task<JsonElement> CallAsync(
        Process server, int id, string tool, string arguments, CancellationToken cancellationToken) =>
        AskAsync(
            server,
            id,
            $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"method":"tools/call","params":{"name":"{{{{tool}}}}","arguments":{{{{arguments}}}}}}""",
            cancellationToken);

    private static string? Text(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString();

    private static string? Code(JsonElement result) =>
        result.GetProperty("_meta").GetProperty(ToolErrors.MetaKey).GetProperty("code").GetString();

    // Like the real plugin with a drawing open, whose ID is d1.
    private static Task<Response> Plugin(Request request, CancellationToken cancel, IProgress<Progress> progress) =>
        Task.FromResult(request.Method switch
        {
            DrawingList.Method => new Response
            {
                Id = request.Id,
                Result = JsonSerializer.SerializeToElement(
                    new DrawingList { Drawings = [new ListedDrawing { Id = "d1", Name = @"C:\Plans\A.dwg", Active = true }] },
                    ProtocolJsonContext.Default.DrawingList),
            },
            DrawingInfo.Method when request.DrawingId == "d1" => new Response
            {
                Id = request.Id,
                Result = JsonSerializer.SerializeToElement(
                    DrawingInfoTests.Samples["saved"].Info, ProtocolJsonContext.Default.DrawingInfo),
            },
            _ => Response.Failure(request.Id, ErrorCode.UnknownMethod, $"Unknown method: {request.Method}"),
        });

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

    /// <summary>Starts the server, then connects like a 2025 client.</summary>
    private async Task<Process> StartLegacyAsync(CancellationToken token, params (string Name, string? Value)[] variables)
    {
        var server = Start(variables);
        await AskAsync(server, 1, Initialize, token);
        await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        return server;
    }

    /// <param name="variables">Set for the server, or removed if null.</param>
    private Process Start(params (string Name, string? Value)[] variables)
    {
        var start = new ProcessStartInfo(ServerPath)
        {
            WorkingDirectory = startFolder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        SetVariables(start.Environment, variables);
        return Process.Start(start)!;
    }

    private void SetVariables(IDictionary<string, string?> environment, (string Name, string? Value)[] variables)
    {
        environment["AUTOCAD_MCP_LOG_DIR"] = logs;
        environment["AUTOCAD_MCP_AUDIT_DIR"] = Path.Combine(Path.GetDirectoryName(logs)!, "audit");

        // The same .NET as the tests, which can be newer than .NET 10 outside CI.
        environment["DOTNET_ROOT"] = Path.GetFullPath(
            Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        if (Environment.Version.Major != 10)
        {
            environment["DOTNET_ROLL_FORWARD"] = "Major";
        }

        foreach (var (name, value) in variables)
        {
            if (value is null)
            {
                environment.Remove(name);
            }
            else
            {
                environment[name] = value;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private void StartPlugin(
        HelloAck ack, Func<Request, CancellationToken, IProgress<Progress>, Task<Response>> handler)
    {
        plugin = new PipeHost(PipeNames.ForProcess(autocadId), ack, handler, _ => { });
        plugin.Start();
    }
}
