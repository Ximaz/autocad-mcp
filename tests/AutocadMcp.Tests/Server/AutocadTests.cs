using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using AutocadMcp.Server;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

public sealed class AutocadTests : IAsyncDisposable
{
    private const int LimitMs = 60_000;
    private const string Answer = """{"a":1}""";
    private const string NotRunning =
        "AutoCAD is not running, or the autocad-mcp plugin is not loaded. Start AutoCAD 2026 and try again.";

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;
    private readonly string pipeName = $"amcp-{Guid.NewGuid():N}";
    private readonly List<IAsyncDisposable> started = [];
    private readonly ConcurrentQueue<string> hostLog = new();
    private readonly BatchTool batch = new();
    private NamedPipeServerStream? extraPipe;

    public async ValueTask DisposeAsync()
    {
        foreach (var item in Enumerable.Reverse(started))
        {
            await item.DisposeAsync();
        }

        if (extraPipe is not null)
        {
            await extraPipe.DisposeAsync();
        }

        TestFolder.Delete(folder);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_server_starts_without_AutoCAD_and_connects_once_it_has_started()
    {
        var token = TestContext.Current.CancellationToken;
        var searches = 0;
        var running = false;
        string Find()
        {
            Interlocked.Increment(ref searches);
            return Volatile.Read(ref running) ? pipeName : throw new ProtocolException(ErrorCode.NotReady, NotRunning);
        }

        await using var server = await StartServerAsync(Find, token);
        Assert.Equal(0, searches);

        Assert.Equal(NotRunning + " Only the user can fix this, so tell them.", Text(await server.SendAsync(Call(2, "echo"), token)));

        StartPlugin(PipeHostTests.Ack);
        Volatile.Write(ref running, true);
        Assert.Equal(Answer, Text(await server.SendAsync(Call(3, "echo"), token)));

        // The connection is kept: no new search.
        var before = searches;
        Assert.Equal(Answer, Text(await server.SendAsync(Call(4, "echo"), token)));
        Assert.Equal(before, searches);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_version_mismatch_gives_both_versions()
    {
        var token = TestContext.Current.CancellationToken;
        StartPlugin(PipeHostTests.Ack with { ProtocolVersion = Handshake.ProtocolVersion + 1 });
        await using var server = await StartServerAsync(() => pipeName, token);

        Assert.Equal(
            $"The server uses protocol version {Handshake.ProtocolVersion}, but the AutoCAD plugin uses version "
            + $"{Handshake.ProtocolVersion + 1}. Install both from the same release. Only the user can fix this, so tell them.",
            Text(await server.SendAsync(Call(2, "echo"), token)));
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_method_that_the_plugin_doesnt_have_means_that_it_is_older()
    {
        var token = TestContext.Current.CancellationToken;
        StartPlugin(PipeHostTests.Ack);
        await using var server = await StartServerAsync(() => pipeName, token);

        var result = await server.SendAsync(Call(2, "draw"), token);

        Assert.Equal(
            "The AutoCAD plugin is older than this server. Ask the user to install both from the same release.",
            Text(result));
        Assert.Equal("unknown_method", result!["_meta"]?[ToolErrors.MetaKey]?["code"]?.GetValue<string>());
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_cancelled_call_cancels_the_request_in_the_plugin_and_has_no_result()
    {
        var token = TestContext.Current.CancellationToken;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        StartPlugin(PipeHostTests.Ack, async (request, cancel, _) =>
        {
            received.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancel);
            }
            finally
            {
                cancelled.TrySetResult();
            }

            return PipeHostTests.Echo(request);
        });
        var server = await StartServerAsync(() => pipeName, token);
        await using (server)
        {
            await server.WriteAsync(Call(2, "echo"), token);
            await received.Task.WaitAsync(token);

            // At once, not when the call's 10 s are over.
            await server.WriteAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":2}}""", token);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.Empty(await server.StopAsync(token));
        }

        Assert.DoesNotContain("run failed", server.ReadLog(), StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task After_a_lost_connection_the_request_is_never_sent_again()
    {
        var token = TestContext.Current.CancellationToken;
        var first = NewPluginPipe();
        await using var server = await StartServerAsync(() => pipeName, token);
        var call = server.SendAsync(Call(2, "echo"), token);

        // The plugin gets the request, then the connection is lost before it answers.
        await using (var connection = await AcceptAsync(first, token))
        {
            Assert.IsType<Request>(await connection.ReadAsync(token));
        }

        var second = NewPluginPipe();
        var again = second.WaitForConnectionAsync(token);

        Assert.Equal(
            "The connection to AutoCAD was lost. The request may still have run. "
            + "Check the drawing before trying again, so that nothing is done twice.",
            Text(await call));
        Assert.False(again.IsCompleted);
    }

    [Fact(Timeout = LimitMs)]
    public async Task When_the_server_stops_it_closes_its_connection_to_AutoCAD()
    {
        var token = TestContext.Current.CancellationToken;
        var pipe = NewPluginPipe();
        var server = await StartServerAsync(() => pipeName, token);
        try
        {
            var call = server.SendAsync(Call(2, "echo"), token);
            await using var connection = await AcceptAsync(pipe, token);
            var request = Assert.IsType<Request>(await connection.ReadAsync(token));
            Assert.Equal(10_000, request.TimeoutMs);
            await connection.WriteAsync(PipeHostTests.Echo(request), token);
            Assert.Equal(Answer, Text(await call));

            await server.DisposeAsync();

            Assert.Null(await connection.ReadAsync(token).WaitAsync(TimeSpan.FromSeconds(10), token));

            // Closing the connection is logged too, before the end.
            Assert.EndsWith(" Stopped.", server.ReadLog().TrimEnd(), StringComparison.Ordinal);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_batch_is_sent_1000_items_at_a_time_and_its_results_are_merged()
    {
        var token = TestContext.Current.CancellationToken;
        var sizes = new ConcurrentQueue<int>();
        var drawings = new ConcurrentQueue<string?>();
        StartPlugin(PipeHostTests.Ack, (request, _, progress) =>
        {
            sizes.Enqueue(request.Params.GetRawText().Length);
            drawings.Enqueue(request.DrawingId);
            var items = Items(request);
            if (items.Contains(37_000))
            {
                return Task.FromResult(Response.Failure(request.Id, ErrorCode.HandlerFailed, "Oops."));
            }

            progress.Report(new Progress { Done = items.Length, Total = items.Length });
            return Task.FromResult(BatchAnswer(request, items));
        });
        await using var server = await StartServerAsync(() => pipeName, token);

        Assert.Equal("done", Text(await server.SendAsync(BatchCall(2, 100_000), token)));
        var result = await batch.Result.Task;

        // Each request is far below the 16 MiB limit.
        Assert.Equal(100, sizes.Count);
        Assert.All(sizes, size => Assert.InRange(size, 1, 64 * 1024));
        Assert.Equal((100_000, 98_999, 0), (result.Total, result.Ok, result.Skipped));

        // All in the conversation's drawing (SRV-12).
        Assert.All(drawings, drawing => Assert.Equal(BatchTool.DrawingId, drawing));

        // The item that failed alone, then all the items of the request that failed.
        Assert.Equal([3_005, .. Enumerable.Range(37_000, 1_000)], result.Failed.Select(item => item.Index));
        Assert.Equal((ErrorCode.NotFound, "No layer named Murs."), (result.Failed[0].Code, result.Failed[0].Message));
        Assert.All(result.Failed.Skip(1), item => Assert.Equal((ErrorCode.HandlerFailed, "Oops."), (item.Code, item.Message)));

        // Each item's handle is its number, so each index must be the same number.
        Assert.Equal(98_999, result.Created.Count);
        Assert.All(result.Created, item => Assert.Equal(item.Index, Convert.ToInt32(item.Handle, 16)));

        // The audit log names both drawings, once each, and the plugin's version (SRV-08).
        var finished = AuditTests.ReadAudit(Path.Combine(folder, "audit"))[^1];
        Assert.Equal("ok", finished["outcome"]!.GetValue<string>());
        Assert.Equal([@"C:\Plans\A.dwg", "B.dwg"], finished["drawings"]!.AsArray().Select(name => name!.GetValue<string>()));
        Assert.Equal("0.1.0", finished["plugin"]!.GetValue<string>());
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_cancelled_batch_sends_no_other_request_and_has_no_answer()
    {
        var token = TestContext.Current.CancellationToken;
        var requests = 0;
        var fourth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        StartPlugin(PipeHostTests.Ack, (request, cancel, _) =>
        {
            if (Interlocked.Increment(ref requests) < 4)
            {
                return Task.FromResult(BatchAnswer(request, Items(request)));
            }

            fourth.TrySetResult();
            return PipeHostTests.Never(cancel);
        });
        var server = await StartServerAsync(() => pipeName, token);
        await using (server)
        {
            await server.WriteAsync(BatchCall(2, 10_000), token);
            await fourth.Task.WaitAsync(token);
            await server.WriteAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":2}}""", token);
            var result = await batch.Result.Task.WaitAsync(token);

            Assert.Equal(4, Volatile.Read(ref requests));
            Assert.Equal((10_000, 3_000, 6_000), (result.Total, result.Ok, result.Skipped));
            Assert.Equal(Enumerable.Range(3_000, 1_000), result.Failed.Select(item => item.Index));
            Assert.All(result.Failed, item => Assert.Equal(ErrorCode.Cancelled, item.Code));
            Assert.Empty(await server.StopAsync(token));
            Assert.Equal("cancelled", AuditTests.ReadAudit(Path.Combine(folder, "audit"))[^1]["outcome"]!.GetValue<string>());
        }
    }

    // The user closes the drawing after the second request (SRV-12).
    [Fact(Timeout = LimitMs)]
    public async Task A_batch_stops_when_its_drawing_is_closed_and_says_how_far_it_got()
    {
        var token = TestContext.Current.CancellationToken;
        var requests = 0;
        StartPlugin(PipeHostTests.Ack, (request, _, _) => Task.FromResult(
            Interlocked.Increment(ref requests) <= 2
                ? BatchAnswer(request, Items(request))
                : Response.Failure(request.Id, ErrorCode.DrawingClosed, "The request's drawing isn't open in AutoCAD.")));
        await using var server = await StartServerAsync(() => pipeName, token);

        var answer = await server.SendAsync(BatchCall(2, 5_000), token);

        Assert.True(answer!["isError"]!.GetValue<bool>());
        Assert.Equal(
            @"The drawing C:\Plans\A.dwg, which this conversation works in, was closed in AutoCAD. Of the 5000 items, "
            + "2000 were done, 0 failed, and 3000 were not done. Ask the user which drawing to use now, then call use_drawing, or open_drawing for a file.",
            Text(answer));
        var error = answer["_meta"]![ToolErrors.MetaKey]!;
        Assert.Equal("drawing_closed", error["code"]!.GetValue<string>());
        Assert.Equal(3_000, error["details"]!["skipped"]!.GetValue<int>());
        Assert.Equal(3, Volatile.Read(ref requests));
    }

    // The plugin takes 300 ms for the first request and 10 s for the second, but the call may only take 1 s.
    [Fact(Timeout = LimitMs)]
    public async Task A_batch_that_takes_too_long_is_cancelled_and_says_how_far_it_got()
    {
        var token = TestContext.Current.CancellationToken;
        var requests = 0;
        var secondLimitMs = 0;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        StartPlugin(PipeHostTests.Ack, async (request, cancel, _) =>
        {
            if (Interlocked.Increment(ref requests) == 1)
            {
                await Task.Delay(300, cancel);
                return BatchAnswer(request, Items(request));
            }

            secondLimitMs = request.TimeoutMs;

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancel);
            }
            finally
            {
                cancelled.TrySetResult();
            }

            return BatchAnswer(request, Items(request));
        });
        await using var server = await StartServerAsync(() => pipeName, token, timeoutSeconds: 1);

        var answer = await server.SendAsync(BatchCall(2, 3_000), token);

        Assert.True(answer!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "AutoCAD did not finish within 1 s, so the rest was cancelled. Of the 3000 items, 1000 were done, "
            + "0 failed, 1000 may have been done, and 1000 were not done. "
            + "Check the drawing before trying again, so that nothing is done twice.",
            Text(answer));
        var error = answer["_meta"]![ToolErrors.MetaKey]!;
        Assert.Equal("timeout", error["code"]!.GetValue<string>());
        Assert.Equal(1_000, error["details"]!["ok"]!.GetValue<int>());

        // The audit log has the error's code and counts (SRV-08).
        var finished = AuditTests.ReadAudit(Path.Combine(folder, "audit"))[^1];
        Assert.Equal("timeout", finished["outcome"]!.GetValue<string>());
        Assert.Equal("""{"total":3000,"ok":1000,"failed":1000,"skipped":1000}""", finished["items"]!.ToJsonString());

        // The plugin got the cancel, and no other request.
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(2, Volatile.Read(ref requests));

        // The limit is for the whole call: the second request only had what the first left.
        Assert.InRange(secondLimitMs, 1, 700);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Progress_reaches_the_client_only_if_it_asked_for_it(bool asked)
    {
        var token = TestContext.Current.CancellationToken;
        StartPlugin(PipeHostTests.Ack, (request, _, progress) =>
        {
            var items = Items(request);
            progress.Report(new Progress { Done = items.Length, Total = items.Length });
            return Task.FromResult(BatchAnswer(request, items));
        });
        await using var server = await StartServerAsync(() => pipeName, token);
        var meta = asked ? ""","_meta":{"progressToken":"p1"}""" : "";

        await server.WriteAsync(
            $$$"""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"batch","arguments":{"count":3000}{{{meta}}} }}""",
            token);
        List<JsonNode> updates = [];
        for (var message = await server.ReadAsync(token); message["id"] is null; message = await server.ReadAsync(token))
        {
            Assert.Equal("notifications/progress", message["method"]!.GetValue<string>());
            updates.Add(message["params"]!);
        }

        if (!asked)
        {
            Assert.Empty(updates);
            return;
        }

        // The first at once, the last always, and maybe the second, if it came 500 ms after the first.
        Assert.All(updates, update => Assert.Equal(("p1", 3000), (update["progressToken"]!.GetValue<string>(), update["total"]!.GetValue<int>())));
        Assert.Equal(1000, updates[0]["progress"]!.GetValue<int>());
        Assert.Equal(3000, updates[^1]["progress"]!.GetValue<int>());
        Assert.InRange(updates.Count, 2, 3);
    }

    [Fact]
    public void Progress_is_sent_at_most_every_500_ms_and_always_at_the_end()
    {
        var clock = new LogFileTests.Clock();
        var start = clock.UtcNow;
        List<ProgressNotificationValue> sent = [];
        var forward = Autocad.Forward(new Recorder(sent), clock);

        foreach (var (ms, done) in (ReadOnlySpan<(int, int)>)[(0, 1), (100, 2), (600, 3), (700, 4), (750, 100)])
        {
            clock.UtcNow = start.AddMilliseconds(ms);
            forward.Report(new Progress { Done = done, Total = 100 });
        }

        Assert.Equal([1f, 3f, 100f], sent.Select(value => value.Progress));
        Assert.All(sent, value => Assert.Equal(100f, value.Total));
    }

    // The space keeps the interpolation's braces apart from the JSON's.
    private static string BatchCall(int id, int count) =>
        $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"method":"tools/call","params":{"name":"batch","arguments":{"count":{{{{count}}}} }}}""";

    private static int[] Items(Request request) =>
        [.. request.Params.GetProperty("items").EnumerateArray().Select(item => item.GetInt32())];

    // Like the plugin's batch runner. Item 3005 fails alone, and each handle is the item's number.
    // The first half of the items are in a drawing, and the others in another.
    private static Response BatchAnswer(Request request, int[] items) => new()
    {
        Id = request.Id,
        Drawing = items[0] < 50_000 ? @"C:\Plans\A.dwg" : "B.dwg",
        Result = JsonSerializer.SerializeToElement(
            new BatchResult
            {
                Total = items.Length,
                Ok = items.Count(item => item != 3_005),
                Skipped = 0,
                Failed =
                [
                    .. items.Select((item, index) => (item, index)).Where(pair => pair.item == 3_005)
                        .Select(pair => new ItemError { Index = pair.index, Code = ErrorCode.NotFound, Message = "No layer named Murs." }),
                ],
                Created =
                [
                    .. items.Select((item, index) => (item, index)).Where(pair => pair.item != 3_005)
                        .Select(pair => new CreatedObject { Index = pair.index, Handle = $"{pair.item:X}" }),
                ],
            },
            ProtocolJsonContext.Default.BatchResult),
    };

    private static string Call(int id, string method) =>
        $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"method":"tools/call","params":{"name":"run","arguments":{"method":"{{{{method}}}}"}}}""";

    private static string Text(JsonNode? result) => result!["content"]![0]!["text"]!.GetValue<string>();

    private static async Task<MessageConnection> AcceptAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        await pipe.WaitForConnectionAsync(token);
        var connection = new MessageConnection(pipe);
        await Handshake.AcceptAsync(connection, PipeHostTests.Ack, token);
        return connection;
    }

    // Like the real plugin, which refuses unknown methods before doing anything.
    private static Task<Response> Plugin(Request request, CancellationToken cancel, IProgress<Progress> progress) =>
        Task.FromResult(
            request.Method == "echo"
                ? PipeHostTests.Echo(request)
                : Response.Failure(request.Id, ErrorCode.UnknownMethod, $"Unknown method: {request.Method}"));

    private async Task<ServerExchange> StartServerAsync(
        Func<string> findAutocad, CancellationToken token, int timeoutSeconds = 10)
    {
        var server = new ServerExchange(
            folder,
            builder => builder.WithTools(
                [
                    ToolCatalogue.Tool(typeof(PluginTools), nameof(PluginTools.Run)),
                    ToolCatalogue.Tool(typeof(BatchTool), nameof(BatchTool.RunAsync), batch),
                ]),
            findAutocad,
            new Settings { Timeout = TimeSpan.FromSeconds(timeoutSeconds), AuditFolder = Path.Combine(folder, "audit") });
        await server.SendAsync(ServerExchange.Initialize, token);
        await server.SendAsync(ServerExchange.Initialized, token);
        return server;
    }

    private void StartPlugin(
        HelloAck ack, Func<Request, CancellationToken, IProgress<Progress>, Task<Response>>? handler = null)
    {
        extraPipe ??= PipeHostTests.OpenExtraPipe(pipeName);
        var host = new PipeHost(pipeName, ack, handler ?? Plugin, hostLog.Enqueue);
        host.Start();
        started.Add(host);
    }

    private NamedPipeServerStream NewPluginPipe()
    {
        var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        started.Add(pipe);
        return pipe;
    }

    private static class PluginTools
    {
        [McpServerTool(Name = "run")]
        public static async Task<string> Run(McpServer server, string method, CancellationToken cancellationToken) =>
            (await Autocad.RunAsync(server, method, JsonElement.Parse(Answer), cancellationToken)).GetRawText();
    }

    // One per test, because the tests of a class run at the same time.
    private sealed class BatchTool
    {
        public const string DrawingId = "d1";

        public TaskCompletionSource<BatchResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Sends the numbers from 0 to count - 1 to the plugin's "batch" method, in the drawing
        /// <see cref="DrawingId"/>, as if use_drawing had chosen it.
        /// </summary>
        [McpServerTool(Name = "batch")]
        public async Task<string> RunAsync(
            RequestContext<CallToolRequestParams> call,
            int count,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken cancellationToken)
        {
            call.Services!.GetRequiredService<Conversations>().Use(call, new ChosenDrawing(DrawingId, @"C:\Plans\A.dwg"));
            Result.TrySetResult(await Autocad.RunBatchAsync(
                call,
                "batch",
                [.. Enumerable.Range(0, count)],
                chunk => JsonElement.Parse($$"""{"items":[{{string.Join(',', chunk)}}]}"""),
                progress,
                cancellationToken));
            return "done";
        }
    }

    private sealed class Recorder(List<ProgressNotificationValue> sent) : IProgress<ProgressNotificationValue>
    {
        public void Report(ProgressNotificationValue value) => sent.Add(value);
    }
}
