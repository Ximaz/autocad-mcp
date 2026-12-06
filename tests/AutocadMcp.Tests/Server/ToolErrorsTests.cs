using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using AutocadMcp.Protocol;
using AutocadMcp.Server;
using AutocadMcp.Shared;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

public sealed class ToolErrorsTests : IDisposable
{
    private const int LimitMs = 60_000;
    private const string Secret = "SECRET";
    private const string CheckFirst = "Check the drawing before trying again, so that nothing is done twice.";

    // Each code, a message it can have, and the whole text that the model gets.
    private static readonly Dictionary<string, (string Message, string Text)> Snapshot = new()
    {
        ["version_mismatch"] = (
            "The server uses protocol version 2, but the AutoCAD plugin uses version 1. Install both from the same release.",
            "The server uses protocol version 2, but the AutoCAD plugin uses version 1. Install both from the same release. "
            + "Only the user can fix this, so tell them."),
        ["not_ready"] = (
            "No drawing is open in AutoCAD.",
            "No drawing is open in AutoCAD. Only the user can fix this, so tell them."),
        ["drawing_closed"] = (
            @"The drawing C:\Plans\A.dwg, which this conversation works in, was closed in AutoCAD, so nothing was done.",
            @"The drawing C:\Plans\A.dwg, which this conversation works in, was closed in AutoCAD, so nothing was done. "
            + "Ask the user which drawing to use now, then call use_drawing, or open_drawing for a file."),
        ["no_drawing"] = (
            "This conversation has no drawing yet, so nothing was done.",
            "This conversation has no drawing yet, so nothing was done. If the user named a drawing that is open in AutoCAD, "
            + "or asked for the one selected there, call use_drawing with its name or \"selected\". If they gave a drawing's file, call "
            + "open_drawing, and if they asked for a new drawing, call new_drawing. Otherwise, ask the user which drawing "
            + "to use: if you worked in one earlier, ask whether to continue in it."),
        ["busy"] = (
            "AutoCAD is busy: a command or a dialog is open, or another request is running. This request did not run.",
            "AutoCAD is busy: a command or a dialog is open, or another request is running. This request did not run. "
            + "Try again later. If it is still busy, ask the user to finish the command or close the dialog."),
        ["invalid_arguments"] = (
            "Invalid params: radius must be greater than 0 (got -2.5). Path: $.items[1]",
            "Invalid params: radius must be greater than 0 (got -2.5). Path: $.items[1]. "
            + "Correct the arguments, then try again."),
        ["unknown_method"] = (
            "Unknown method: draw",
            "The AutoCAD plugin is older than this server. Ask the user to install both from the same release."),
        ["validation_failed"] = (
            "items[3].radius: must be greater than 0 (got -2)",
            "items[3].radius: must be greater than 0 (got -2). Correct the arguments, then try again."),
        ["readonly_mode"] = (
            "",
            "This server is in read-only mode, so nothing was changed. Only the user can turn it off, so tell them."),
        ["audit_unavailable"] = (
            "The audit log can't be written.",
            "The audit log can't be written. Nothing was changed. Only the user can fix this, so tell them."),
        ["connection_lost"] = (
            "The connection to AutoCAD was lost. The request may still have run.",
            "The connection to AutoCAD was lost. The request may still have run. " + CheckFirst),
        ["timeout"] = (
            "AutoCAD did not answer within 1000 ms. The request was cancelled, but may still have run.",
            "AutoCAD did not answer within 1000 ms. The request was cancelled, but may still have run. " + CheckFirst),
        ["cancelled"] = (
            "The connection to AutoCAD is closing.",
            "The connection to AutoCAD is closing. " + CheckFirst),
        ["not_found"] = (
            "There is no layer called Walls",
            "There is no layer called Walls. Check the names and handles. " + CheckFirst),
        ["frame_too_large"] = (
            "ProtocolException: The message has 20000000 bytes, but the limit is 16777216.",
            "The message has 20000000 bytes, but the limit is 16777216. Use less data at a time. " + CheckFirst),
        ["handler_failed"] = (
            "Exception: eLockViolation",
            "AutoCAD could not finish this: eLockViolation. " + CheckFirst),
        ["internal_error"] = (
            "",
            "This server had an unexpected error, and its log has the details. " + CheckFirst),
    };

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;

    public void Dispose() => TestFolder.Delete(folder);

    [Fact]
    public void Every_code_has_the_agreed_text()
    {
        string[] codes =
        [
            .. Enum.GetValues<ErrorCode>().Select(ToolErrors.NameOf),
            "validation_failed", "readonly_mode", "audit_unavailable", "no_drawing", "internal_error",
        ];
        Assert.Equal(codes.Order(StringComparer.Ordinal), ToolErrors.Codes.Order(StringComparer.Ordinal));
        Assert.Equal(codes.Order(StringComparer.Ordinal), Snapshot.Keys.Order(StringComparer.Ordinal));

        foreach (var (code, (message, text)) in Snapshot)
        {
            var result = ToolErrors.ToResult(code, message, null);

            Assert.True(result.IsError);
            Assert.Equal(text, Text(result));
            Assert.Equal(code, (string?)result.Meta?[ToolErrors.MetaKey]?["code"]);
        }
    }

    [Theory]
    [InlineData("InvalidOperationException: Oops", "Oops.")]
    [InlineData("Exception: eLockViolation", "eLockViolation.")]
    [InlineData("MyException`1: Oops", "Oops.")]
    [InlineData("Layer Exception: A is locked", "Layer Exception: A is locked.")]
    [InlineData("MyException: Exception of type 'My.MyException' was thrown.", "Unexpected error.")]
    [InlineData("Too small. (Parameter 'x')\r\nActual value was 1.5.", "Too small. (Parameter 'x') Actual value was 1.5.")]
    [InlineData("Really?", "Really?")]
    [InlineData("Stop!", "Stop!")]
    [InlineData("{0} and {name}", "{0} and {name}.")]
    [InlineData("", "Unexpected error.")]
    public void The_message_is_one_clean_line_without_exception_types(string message, string expected)
    {
        var result = ToolErrors.ToResult("validation_failed", message, null);

        Assert.Equal($"{expected} Correct the arguments, then try again.", Text(result));
        Assert.Equal(expected, (string?)result.Meta?[ToolErrors.MetaKey]?["message"]);
    }

    [Fact]
    public void The_details_are_only_in_meta_and_there_is_no_structured_content()
    {
        var details = JsonSerializer.Deserialize<JsonElement>("""{"field":"radius"}""");

        var with = ToolErrors.ToResult("validation_failed", "Wrong.", details);
        var without = ToolErrors.ToResult("validation_failed", "Wrong.", null);

        Assert.Equal("""{"code":"validation_failed","message":"Wrong.","details":{"field":"radius"}}""", Meta(with));
        Assert.Equal("""{"code":"validation_failed","message":"Wrong."}""", Meta(without));
        Assert.Equal(Text(without), Text(with));
        Assert.Null(with.StructuredContent);
        Assert.Null(without.StructuredContent);
    }

    [Fact]
    public void A_plugin_error_keeps_its_code_message_and_details()
    {
        var details = JsonSerializer.Deserialize<JsonElement>("{}");

        var error = new ToolException(
            new ProtocolError { Code = ErrorCode.ConnectionLost, Message = "Lost.", Details = details });

        Assert.Equal(("connection_lost", "Lost."), (error.Code, error.Message));
        Assert.Equal("{}", error.Details?.GetRawText());
    }

    [Fact]
    public void A_code_that_is_not_in_the_table_still_gives_a_safe_error()
    {
        var result = ToolErrors.ToResult("new_code", "Oops.", null);

        Assert.True(result.IsError);
        Assert.Equal(Snapshot["internal_error"].Text, Text(result));
        Assert.Equal("""{"code":"new_code","message":"Oops."}""", Meta(result));
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("plugin", "handler_failed", "AutoCAD could not finish this: SECRET. " + CheckFirst, "plugin failed: handler_failed InvalidOperationException")]
    [InlineData("own", "validation_failed", "SECRET. Correct the arguments, then try again.", "own failed: validation_failed")]
    [InlineData("bug", "internal_error", null, "bug failed: System.InvalidOperationException")]
    [InlineData("sdk", "internal_error", null, "sdk failed: ModelContextProtocol.McpException")]
    [InlineData("stop", "internal_error", null, "stop failed: System.OperationCanceledException")]
    public async Task A_failing_tool_gives_an_error_result_and_the_log_has_no_message(
        string tool, string code, string? text, string logged)
    {
        await using var server = new TestServer(folder);

        var answer = await server.CallAsync(2, tool, TestContext.Current.CancellationToken);

        var result = answer.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.False(result.TryGetProperty("structuredContent", out _));
        Assert.Equal(code, result.GetProperty("_meta").GetProperty(ToolErrors.MetaKey).GetProperty("code").GetString());
        Assert.Equal(
            text ?? Snapshot["internal_error"].Text,
            Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString());
        Assert.DoesNotContain("Exception", answer.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", answer.GetRawText(), StringComparison.Ordinal);
        if (text is null)
        {
            Assert.DoesNotContain(Secret, answer.GetRawText(), StringComparison.Ordinal);
        }

        Assert.Empty(await server.StopAsync(TestContext.Current.CancellationToken));
        var log = server.ReadLog();
        Assert.Contains(logged, log, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, log, StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_log_has_the_stack_trace_of_each_unexpected_exception()
    {
        await using var server = new TestServer(folder);

        await server.CallAsync(2, "bug", TestContext.Current.CancellationToken);

        Assert.Empty(await server.StopAsync(TestContext.Current.CancellationToken));
        var log = server.ReadLog();
        Assert.Contains("bug failed: System.InvalidOperationException", log, StringComparison.Ordinal);
        Assert.Contains(" ---> System.FormatException", log, StringComparison.Ordinal);
        Assert.Contains($"at {typeof(FailingTools).FullName!.Replace('+', '.')}.Inner()", log, StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_sdks_own_exceptions_are_logged_without_their_messages()
    {
        await using var server = new TestServer(folder);

        // The filter lets it through, and the SDK logs it, like an unknown tool's error.
        var answer = await server.CallAsync(2, "protocol", TestContext.Current.CancellationToken);

        Assert.Equal(Secret, answer.GetProperty("error").GetProperty("message").GetString());
        Assert.Empty(await server.StopAsync(TestContext.Current.CancellationToken));
        var log = server.ReadLog();
        Assert.Contains("ModelContextProtocol.McpProtocolException" + Environment.NewLine, log, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, log, StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_unknown_tool_is_a_json_rpc_error()
    {
        await using var server = new TestServer(folder);

        var answer = await server.CallAsync(2, "unknown", TestContext.Current.CancellationToken);

        Assert.Equal(-32602, answer.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(answer.TryGetProperty("result", out _));
        Assert.Empty(await server.StopAsync(TestContext.Current.CancellationToken));
        Assert.DoesNotContain("unknown failed", server.ReadLog(), StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_cancelled_call_has_no_result_and_is_not_a_failure()
    {
        await using var server = new TestServer(folder);
        await server.SendAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"wait","arguments":{}}}""",
            TestContext.Current.CancellationToken);
        await server.Tools.Waiting.Task.WaitAsync(TestContext.Current.CancellationToken);

        await server.SendAsync(
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":2}}""",
            TestContext.Current.CancellationToken);
        await server.Tools.Stopped.Task.WaitAsync(TestContext.Current.CancellationToken);

        // The tool has stopped, but its call may not have finished yet. Stopping the server
        // waits for it, so nothing can be answered or logged after this.
        Assert.Empty(await server.StopAsync(TestContext.Current.CancellationToken));
        Assert.Contains("Stopped.", server.ReadLog(), StringComparison.Ordinal);
        Assert.DoesNotContain("wait failed", server.ReadLog(), StringComparison.Ordinal);
    }

    private static string Text(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private static string? Meta(CallToolResult result) => result.Meta?[ToolErrors.MetaKey]?.ToJsonString();

    private sealed class TestServer : IAsyncDisposable
    {
        private readonly string folder;
        private readonly Pipe input = new();
        private readonly Pipe output = new();
        private readonly StreamReader answers;
        private readonly Task run;
        private bool initialized;

        public TestServer(string folder)
        {
            this.folder = folder;
            answers = new StreamReader(output.Reader.AsStream());
            run = ServerHost.RunAsync(
                new LogFile("server", folder, 1, TimeProvider.System),
                server => server
                    .WithStreamServerTransport(input.Reader.AsStream(), output.Writer.AsStream())
                    .WithTools(Tools),
                settings: new Settings { AuditFolder = Path.Combine(folder, "audit") });
        }

        public FailingTools Tools { get; } = new();

        public async Task SendAsync(string message, CancellationToken cancellationToken)
        {
            if (!initialized)
            {
                initialized = true;
                await SendAsync(
                    """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""",
                    cancellationToken);
                await ReadAsync(cancellationToken);
                await SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", cancellationToken);
            }

            await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), cancellationToken);
        }

        public async Task<JsonElement> CallAsync(int id, string tool, CancellationToken cancellationToken)
        {
            await SendAsync(
                $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"method":"tools/call","params":{"name":"{{{{tool}}}}","arguments":{}}}""",
                cancellationToken);
            return await ReadAsync(cancellationToken);
        }

        /// <summary>
        /// Only after <see cref="StopAsync"/>. While the server runs, Windows can refuse to open
        /// the file, and reading it could make the server lose a line.
        /// </summary>
        public string ReadLog()
        {
            Assert.True(run.IsCompletedSuccessfully);
            return string.Concat(Directory.GetFiles(folder).Select(File.ReadAllText));
        }

        /// <summary>Waits for all the calls, then returns the answers that weren't read yet.</summary>
        public async Task<IReadOnlyList<string>> StopAsync(CancellationToken cancellationToken)
        {
            await input.Writer.CompleteAsync();
            await run;
            await output.Writer.CompleteAsync();
            return (await answers.ReadToEndAsync(cancellationToken))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        public async ValueTask DisposeAsync()
        {
            await input.Writer.CompleteAsync();
            await run;
            answers.Dispose();
        }

        private async Task<JsonElement> ReadAsync(CancellationToken cancellationToken) =>
            JsonSerializer.Deserialize<JsonElement>((await answers.ReadLineAsync(cancellationToken))!);
    }

    private sealed class FailingTools
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        [McpServerTool(Name = "plugin")]
        public static string Plugin() => throw new ToolException(
            new ProtocolError { Code = ErrorCode.HandlerFailed, Message = $"InvalidOperationException: {Secret}" });

        [McpServerTool(Name = "own")]
        public static string Own() => throw new ToolException(ToolErrors.ValidationFailed, Secret);

        [McpServerTool(Name = "bug")]
        public static string Bug()
        {
            try
            {
                Inner();
            }
            catch (FormatException e)
            {
                throw new InvalidOperationException(Secret, e);
            }

            return "";
        }

        [McpServerTool(Name = "sdk")]
        public static string Sdk() => throw new McpException(Secret);

        [McpServerTool(Name = "protocol")]
        public static string Protocol() => throw new McpProtocolException(Secret, McpErrorCode.InvalidParams);

        // It wasn't cancelled, so this is an error.
        [McpServerTool(Name = "stop")]
        public static string Stop() => throw new OperationCanceledException(Secret);

        [McpServerTool(Name = "wait")]
        public async Task<string> WaitAsync(CancellationToken cancellationToken)
        {
            Waiting.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                Stopped.SetResult();
            }

            return "";
        }

        private static void Inner() => throw new FormatException(Secret);
    }
}
