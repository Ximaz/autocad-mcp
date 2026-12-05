using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using AutocadMcp.Protocol;
using Xunit;
using Handler = System.Func<
    AutocadMcp.Protocol.Request,
    System.Threading.CancellationToken,
    System.IProgress<AutocadMcp.Protocol.Progress>,
    System.Threading.Tasks.Task<AutocadMcp.Protocol.Response>>;

namespace AutocadMcp.Tests;

public sealed class PipeClientTests : IDisposable
{
    private const int LimitMs = 20_000;

    // Longer than the tests, so a request that waits for it fails its test.
    private const int NeverMs = 60_000;

    private const string NotRunning = "AutoCAD is not running.";

    private static readonly Dictionary<string, byte[]> InvalidFrames = new()
    {
        ["invalid JSON"] = [2, 0, 0, 0, (byte)'{', (byte)'}'],
        ["empty frame"] = [0, 0, 0, 0],
        ["frame too large"] = [255, 255, 255, 255],
        ["wrong message"] = Frame(new Cancel { Id = 1 }),
    };

    // Short: on macOS, the name is part of a path limited to 104 characters.
    private readonly string pipeName = $"amcp-{Guid.NewGuid():N}";
    private readonly ConcurrentQueue<string> hostLog = new();
    private readonly ConcurrentQueue<string> clientLog = new();
    private NamedPipeServerStream? extraPipe;
    private int searches;

    public static TheoryData<string> InvalidFrameNames() => [.. InvalidFrames.Keys];

    public void Dispose() => extraPipe?.Dispose();

    [Fact(Timeout = LimitMs)]
    public async Task A_hundred_requests_at_once_get_their_own_answers()
    {
        var token = TestContext.Current.CancellationToken;
        var arrived = 0;
        var allArrived = NewSignal();
        await using var host = Start(async (request, _, _) =>
        {
            if (Interlocked.Increment(ref arrived) == 100)
            {
                allArrived.SetResult();
            }

            await allArrived.Task;
            return PipeHostTests.Echo(request);
        });
        await using var client = NewClient();

        var answers = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => SendAsync(client, i, token)));

        for (var i = 0; i < answers.Length; i++)
        {
            AssertEcho(i, answers[i]);
        }

        Assert.Equal(100, answers.Select(answer => answer.Id).Distinct().Count());
    }

    // For speed: only the first request may look for the pipe and connect.
    [Fact(Timeout = LimitMs)]
    public async Task Requests_reuse_the_open_connection_without_looking_for_the_pipe()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(PipeHostTests.EchoHandler);
        await using var client = NewClient();

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => SendAsync(client, i, token)));
        for (var i = 0; i < 20; i++)
        {
            AssertEcho(i, await SendAsync(client, i, token));
        }

        Assert.Equal(1, searches);
        Assert.Single(hostLog, line => line == "A client connected.");
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_plugin_gets_the_method_the_parameters_the_drawing_and_the_time_limit()
    {
        var token = TestContext.Current.CancellationToken;
        Request? received = null;
        await using var host = Start((request, _, _) =>
        {
            received = request;
            return Task.FromResult(PipeHostTests.Echo(request));
        });
        await using var client = NewClient();

        await client.SendAsync("draw", JsonSerializer.SerializeToElement(5), "d1", 1234, null, token);

        Assert.NotNull(received);
        Assert.Equal(("draw", 5, "d1", 1234), (received.Method, received.Params.GetInt32(), received.DrawingId, received.TimeoutMs));
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_time_limit_that_is_not_positive_is_refused(int timeoutMs)
    {
        var token = TestContext.Current.CancellationToken;
        await using var client = NewClient();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => SendAsync(client, 1, token, timeoutMs));
        Assert.Equal(0, searches);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_failed_search_is_tried_again_once()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(PipeHostTests.EchoHandler);
        await using var client = NewClient(() => searches == 1 ? throw NotFound() : pipeName);

        AssertEcho(1, await SendAsync(client, 1, token));

        Assert.Equal(2, searches);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Requests_share_a_failed_search_and_the_next_request_searches_again()
    {
        var token = TestContext.Current.CancellationToken;
        var running = false;
        await using var host = Start(PipeHostTests.EchoHandler);
        await using var client = NewClient(() => running ? pipeName : throw NotFound());

        var time = Stopwatch.StartNew();
        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => SendAsync(client, i, token)));
        Assert.InRange(time.Elapsed.TotalSeconds, 0.2, 2);
        Assert.All(answers, answer => Assert.Equal(NotRunning, AssertError(ErrorCode.NotReady, answer)));
        Assert.Equal(2, searches);

        running = true;
        AssertEcho(1, await SendAsync(client, 1, token));
        Assert.Equal(3, searches);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_unexpected_error_in_the_search_is_reported_and_logged()
    {
        var token = TestContext.Current.CancellationToken;
        await using var client = NewClient(() => throw new IOException("broken"));

        var message = AssertError(ErrorCode.NotReady, await SendAsync(client, 1, token));

        Assert.Equal("Could not connect to AutoCAD: broken", message);
        Assert.Contains("Could not connect to AutoCAD: IOException: broken", clientLog);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_pipe_that_does_not_exist_gives_an_error_after_2_seconds()
    {
        var token = TestContext.Current.CancellationToken;
        await using var client = NewClient();

        var time = Stopwatch.StartNew();
        var message = AssertError(ErrorCode.NotReady, await SendAsync(client, 1, token));

        Assert.InRange(time.Elapsed.TotalSeconds, 1.9, 4);
        Assert.Contains("4 other clients", message, StringComparison.Ordinal);
    }

    // Like an AutoCAD that closes or crashes right after the search.
    [Fact(Timeout = LimitMs)]
    public async Task A_connection_closed_during_the_handshake_gives_an_error_and_the_next_request_works()
    {
        var token = TestContext.Current.CancellationToken;
        await using var client = NewClient();
        Task<Response> first;
        await using (var pipe = NewPluginPipe())
        {
            first = SendAsync(client, 1, token);
            await pipe.WaitForConnectionAsync(token);
        }

        AssertError(ErrorCode.NotReady, await first);

        await using var host = Start(PipeHostTests.EchoHandler);
        AssertEcho(2, await SendAsync(client, 2, token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Another_version_gives_an_error_with_both_versions()
    {
        var token = TestContext.Current.CancellationToken;
        const int other = Handshake.ProtocolVersion + 1;
        await using var host = Start(PipeHostTests.EchoHandler, PipeHostTests.Ack with { ProtocolVersion = other });
        await using var client = NewClient();

        var message = AssertError(ErrorCode.VersionMismatch, await SendAsync(client, 1, token));

        Assert.Contains($"version {Handshake.ProtocolVersion}", message, StringComparison.Ordinal);
        Assert.Contains($"version {other}", message, StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_timeout_cancels_the_request_in_the_plugin()
    {
        var token = TestContext.Current.CancellationToken;
        var cancelled = NewSignal();
        await using var host = Start(async (request, cancel, _) =>
        {
            if (request.Params.GetInt32() == 2)
            {
                return PipeHostTests.Echo(request);
            }

            return await UntilCancelled(cancelled, cancel);
        });
        await using var client = NewClient();

        var time = Stopwatch.StartNew();
        var message = AssertError(ErrorCode.Timeout, await SendAsync(client, 1, token, timeoutMs: 100));

        Assert.InRange(time.Elapsed.TotalSeconds, 1, 4);
        Assert.Contains("100 ms", message, StringComparison.Ordinal);
        await cancelled.Task.WaitAsync(token);
        AssertEcho(2, await SendAsync(client, 2, token));
        Assert.Equal(1, searches);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_answer_of_the_plugin_at_its_time_limit_replaces_the_timeout()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(async (request, _, _) =>
        {
            await Task.Delay(request.TimeoutMs, CancellationToken.None);
            return Response.Failure(request.Id, ErrorCode.Busy, "A dialog is open.");
        });
        await using var client = NewClient();
        await SendAsync(client, 1, token, timeoutMs: 1);

        Assert.Equal("A dialog is open.", AssertError(ErrorCode.Busy, await SendAsync(client, 2, token, timeoutMs: 300)));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Cancelling_only_stops_its_own_request()
    {
        var token = TestContext.Current.CancellationToken;
        var started = new CountdownEvent(2);
        var cancelled = new ConcurrentQueue<int>();
        var firstCancelled = NewSignal();
        var release = NewSignal();
        await using var host = Start(async (request, cancel, _) =>
        {
            using var registration = cancel.Register(() =>
            {
                cancelled.Enqueue(request.Params.GetInt32());
                firstCancelled.TrySetResult();
            });
            started.Signal();
            await release.Task;
            return PipeHostTests.Echo(request);
        });
        await using var client = NewClient();
        using var cancelFirst = new CancellationTokenSource();
        var first = SendAsync(client, 1, cancelFirst.Token);
        var second = SendAsync(client, 2, token);
        await Task.Run(() => started.Wait(token), token);

        await cancelFirst.CancelAsync();

        // Before the plugin's answer: its handler is still running.
        AssertError(ErrorCode.Cancelled, await first);
        await firstCancelled.Task.WaitAsync(token);
        release.SetResult();
        AssertEcho(2, await second);
        Assert.Equal([1], cancelled);
        started.Dispose();
    }

    [Fact(Timeout = LimitMs)]
    public async Task Cancelling_while_connecting_does_not_stop_the_other_requests()
    {
        var token = TestContext.Current.CancellationToken;
        await using var client = NewClient();
        await using var pipe = NewPluginPipe();
        using var cancelFirst = new CancellationTokenSource();
        var first = SendAsync(client, 1, cancelFirst.Token);
        var second = SendAsync(client, 2, token);
        var third = SendAsync(client, 3, token, timeoutMs: 1);
        await pipe.WaitForConnectionAsync(token);

        await cancelFirst.CancelAsync();
        AssertError(ErrorCode.Cancelled, await first);
        AssertError(ErrorCode.Timeout, await third);

        // Only the second request is sent.
        await using var plugin = new MessageConnection(pipe);
        await Handshake.AcceptAsync(plugin, PipeHostTests.Ack, token);
        var request = Assert.IsType<Request>(await plugin.ReadAsync(token));
        await plugin.WriteAsync(PipeHostTests.Echo(request), token);
        AssertEcho(2, await second);
        Assert.Equal(1, searches);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Answers_and_progress_that_nobody_waits_for_are_ignored()
    {
        var token = TestContext.Current.CancellationToken;
        await using var client = NewClient();
        using var cancelFirst = new CancellationTokenSource();
        var updates = new Updates();
        var first = SendAsync(client, 1, cancelFirst.Token, progress: updates);
        await using var plugin = await AcceptAsync(token);
        var request = Assert.IsType<Request>(await plugin.ReadAsync(token));
        await cancelFirst.CancelAsync();
        AssertError(ErrorCode.Cancelled, await first);
        Assert.Equal(new Cancel { Id = request.Id }, await plugin.ReadAsync(token));

        var second = SendAsync(client, 2, token);
        var next = Assert.IsType<Request>(await plugin.ReadAsync(token));
        foreach (var id in new[] { request.Id, 999 })
        {
            await plugin.WriteAsync(new ProgressMessage { Id = id, Progress = new Progress { Done = 1, Total = 1 } }, token);
            await plugin.WriteAsync(new Response { Id = id }, token);
        }

        await plugin.WriteAsync(PipeHostTests.Echo(next), token);

        // A second answer to the same request.
        await plugin.WriteAsync(PipeHostTests.Echo(next), token);
        AssertEcho(2, await second);
        var third = SendAsync(client, 3, token);
        await plugin.WriteAsync(PipeHostTests.Echo(Assert.IsType<Request>(await plugin.ReadAsync(token))), token);
        AssertEcho(3, await third);
        Assert.Empty(updates.Received);
        Assert.Equal(1, searches);
    }

    // Like a crash: the plugin doesn't answer before closing.
    [Fact(Timeout = LimitMs)]
    public async Task Losing_the_connection_fails_the_pending_requests_and_the_next_one_reconnects()
    {
        var token = TestContext.Current.CancellationToken;
        await using var client = NewClient();
        for (var round = 1; round <= 20; round++)
        {
            var pending = new[] { SendAsync(client, 1, token), SendAsync(client, 2, token) };
            await using (var plugin = await AcceptAsync(token))
            {
                Assert.IsType<Request>(await plugin.ReadAsync(token));
                Assert.IsType<Request>(await plugin.ReadAsync(token));
            }

            // The next round starts as soon as a request has its error.
            await Task.WhenAny(pending);
            foreach (var request in pending)
            {
                Assert.Contains("lost", AssertError(ErrorCode.ConnectionLost, await request), StringComparison.Ordinal);
            }

            Assert.Equal(round, searches);
        }
    }

    // The progress code blocks the reading side, so it can't see that the connection is closed.
    [Fact(Timeout = LimitMs)]
    public async Task A_failed_write_waits_for_the_reading_side_before_reporting_the_loss()
    {
        var token = TestContext.Current.CancellationToken;
        var blocked = NewSignal();
        using var release = new ManualResetEventSlim();
        await using var client = NewClient();
        var first = SendAsync(client, 1, token, progress: new Updates(() =>
        {
            blocked.SetResult();
            release.Wait(LimitMs / 2, token);
        }));
        await using (var plugin = await AcceptAsync(token))
        {
            var request = Assert.IsType<Request>(await plugin.ReadAsync(token));
            await plugin.WriteAsync(
                new ProgressMessage { Id = request.Id, Progress = new Progress { Done = 1, Total = 2 } }, token);
            await blocked.Task.WaitAsync(token);
        }

        // If this one had its error now, the next one would use the same closed connection.
        var second = SendAsync(client, 2, token);
        await Task.Delay(500, token);
        Assert.False(second.IsCompleted);

        release.Set();
        AssertError(ErrorCode.ConnectionLost, await first);
        AssertError(ErrorCode.ConnectionLost, await second);
        await using var host = Start(PipeHostTests.EchoHandler);
        AssertEcho(3, await SendAsync(client, 3, token));
        Assert.Equal(2, searches);
    }

    // Each request is sent just as the connection closes, so writing it can fail before the
    // reading side sees that the connection is closed.
    [Fact(Timeout = LimitMs)]
    public async Task Only_one_request_at_a_time_is_lost_when_the_connection_closes()
    {
        var token = TestContext.Current.CancellationToken;
        await using var client = NewClient();
        var sent = SendAsync(client, 0, token);
        var plugin = await AcceptAsync(token);
        for (var round = 1; round <= 200; round++)
        {
            await plugin.WriteAsync(PipeHostTests.Echo(Assert.IsType<Request>(await plugin.ReadAsync(token))), token);
            AssertEcho(round - 1, await sent);

            var restarted = AcceptAsync(token);
            await plugin.DisposeAsync();
            sent = SendAsync(client, round, token);
            if (await Task.WhenAny(sent, restarted) == sent)
            {
                Assert.Contains("lost", AssertError(ErrorCode.ConnectionLost, await sent), StringComparison.Ordinal);
                sent = SendAsync(client, round, token);
            }

            // If the second request is lost too, nothing connects.
            Assert.Same(restarted, await Task.WhenAny(restarted, sent));
            plugin = await restarted;
        }

        await plugin.DisposeAsync();
        Assert.Contains("lost", AssertError(ErrorCode.ConnectionLost, await sent), StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_request_is_never_sent_again_after_losing_the_connection()
    {
        var token = TestContext.Current.CancellationToken;
        await using var client = NewClient();
        var lost = SendAsync(client, 1, token);
        await using (var plugin = await AcceptAsync(token))
        {
            Assert.IsType<Request>(await plugin.ReadAsync(token));
        }

        AssertError(ErrorCode.ConnectionLost, await lost);
        var next = SendAsync(client, 2, token);
        await using var restarted = await AcceptAsync(token);
        var request = Assert.IsType<Request>(await restarted.ReadAsync(token));
        await restarted.WriteAsync(PipeHostTests.Echo(request), token);
        AssertEcho(2, await next);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Stopping_the_host_cancels_the_pending_requests_and_the_next_one_reconnects()
    {
        var token = TestContext.Current.CancellationToken;
        var started = NewSignal();
        var running = true;
        await using var client = NewClient(() => running ? pipeName : throw NotFound());
        Task<Response> pending;
        await using (Start((_, cancel, _) =>
        {
            started.SetResult();
            return PipeHostTests.Never(cancel);
        }))
        {
            pending = SendAsync(client, 1, token);
            await started.Task.WaitAsync(token);
        }

        running = false;
        AssertError(ErrorCode.Cancelled, await pending);
        Assert.Equal(NotRunning, AssertError(ErrorCode.NotReady, await SendUntilClosedAsync(client, token)));

        running = true;
        await using var restarted = Start(PipeHostTests.EchoHandler);
        AssertEcho(2, await SendAsync(client, 2, token));
    }

    [Theory(Timeout = LimitMs)]
    [MemberData(nameof(InvalidFrameNames))]
    public async Task An_invalid_message_fails_the_pending_requests_and_the_next_one_reconnects(string name)
    {
        var token = TestContext.Current.CancellationToken;
        await using var client = NewClient();
        await using (var pipe = NewPluginPipe())
        {
            var pending = SendAsync(client, 1, token);
            await using var plugin = await AcceptAsync(pipe, token);
            Assert.IsType<Request>(await plugin.ReadAsync(token));

            await pipe.WriteAsync(InvalidFrames[name], token);

            AssertError(ErrorCode.ConnectionLost, await pending);
            Assert.Null(await plugin.ReadAsync(token));
        }

        Assert.Contains(clientLog, line => line.StartsWith("Lost the connection to AutoCAD: ", StringComparison.Ordinal));
        await using var host = Start(PipeHostTests.EchoHandler);
        AssertEcho(2, await SendAsync(client, 2, token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_request_that_is_too_large_gives_an_error_and_the_next_one_works()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(PipeHostTests.EchoHandler);
        await using var client = NewClient();
        var tooLarge = JsonSerializer.SerializeToElement(new string('a', MessageConnection.MaxPayloadSize));

        AssertError(ErrorCode.FrameTooLarge, await client.SendAsync("echo", tooLarge, null, NeverMs, null, token));

        AssertEcho(2, await SendAsync(client, 2, token));
        Assert.Equal(1, searches);
    }

    // The plugin doesn't read, so the first request fills the pipe and blocks the second one.
    [Fact(Timeout = LimitMs)]
    public async Task The_time_limit_also_covers_sending()
    {
        var token = TestContext.Current.CancellationToken;
        await using var client = NewClient();
        var big = JsonSerializer.SerializeToElement(new string('a', 8 * 1024 * 1024));
        var first = client.SendAsync("echo", big, null, 1, null, token);
        await using var plugin = await AcceptAsync(token);
        var second = SendAsync(client, 2, token, timeoutMs: 1);

        AssertError(ErrorCode.Timeout, await first);
        AssertError(ErrorCode.Timeout, await second);
    }

    // The clock doesn't move, so each request sends its first update and its last one.
    [Fact(Timeout = LimitMs)]
    public async Task Each_request_gets_its_own_progress_in_order()
    {
        var token = TestContext.Current.CancellationToken;
        var bothStarted = new Barrier(2);
        await using var host = Start(
            (request, cancel, progress) =>
            {
                bothStarted.SignalAndWait(cancel);
                var total = request.Params.GetInt32();
                for (var i = 1; i <= total; i++)
                {
                    progress.Report(new Progress { Done = i, Total = total });
                }

                return Task.FromResult(PipeHostTests.Echo(request));
            },
            time: new LogFileTests.Clock());
        await using var client = NewClient();
        var updates = new[] { new Updates(), new Updates() };

        // The answer comes after the last update.
        var answers = new[]
        {
            SendAsync(client, 20, token, progress: updates[0]), SendAsync(client, 30, token, progress: updates[1]),
        };
        await Task.WhenAll(answers);

        Assert.Equal([(1, 20), (20, 20)], updates[0].Received);
        Assert.Equal([(1, 30), (30, 30)], updates[1].Received);
        bothStarted.Dispose();
    }

    [Fact(Timeout = LimitMs)]
    public async Task Progress_is_optional()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start((request, _, progress) =>
        {
            progress.Report(new Progress { Done = 1, Total = 1 });
            return Task.FromResult(PipeHostTests.Echo(request));
        });
        await using var client = NewClient();

        AssertEcho(1, await SendAsync(client, 1, token));
        AssertEcho(2, await SendAsync(client, 2, token));
        Assert.Equal(1, searches);
    }

    // It must not throw. If it does, no request may wait forever.
    [Fact(Timeout = LimitMs)]
    public async Task An_error_in_the_progress_code_only_closes_the_connection()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(async (request, cancel, progress) =>
        {
            if (request.Params.GetInt32() == 2)
            {
                return PipeHostTests.Echo(request);
            }

            progress.Report(new Progress { Done = 1, Total = 1 });
            return await PipeHostTests.Never(cancel);
        });
        await using var client = NewClient();

        var answer = await SendAsync(client, 1, token, progress: new Updates(() => ExceptionTextTests.Throw<object>()));

        AssertError(ErrorCode.ConnectionLost, answer);
        ExceptionTextTests.AssertLogged(Assert.Single(clientLog, line => line.StartsWith("Lost the connection to AutoCAD: ", StringComparison.Ordinal)));
        AssertEcho(2, await SendAsync(client, 2, token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Code_that_blocks_after_its_answer_does_not_block_the_other_answers()
    {
        var token = TestContext.Current.CancellationToken;
        using var secondAnswered = new ManualResetEventSlim();
        await using var client = NewClient();
        var first = SendAsync(client, 1, token);
        var second = SendAsync(client, 2, token);
        await using var plugin = await AcceptAsync(token);
        var requests = new[] { await plugin.ReadAsync(token), await plugin.ReadAsync(token) }.Cast<Request>().ToList();
        var blocked = first.ContinueWith(
            _ => secondAnswered.Wait(LimitMs / 2, token), token, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        foreach (var request in requests.OrderBy(request => request.Params.GetInt32()))
        {
            await plugin.WriteAsync(PipeHostTests.Echo(request), token);
        }

        AssertEcho(2, await second);
        secondAnswered.Set();
        Assert.True(await blocked);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Closing_the_client_fails_the_pending_requests_and_cancels_them_in_the_plugin()
    {
        var token = TestContext.Current.CancellationToken;
        var started = NewSignal();
        var cancelled = NewSignal();
        await using var host = Start((_, cancel, _) =>
        {
            started.SetResult();
            return UntilCancelled(cancelled, cancel);
        });
        var client = NewClient();
        var pending = SendAsync(client, 1, token);
        await started.Task.WaitAsync(token);

        await client.DisposeAsync();

        // Its last line is already written: a log file can be closed after this.
        Assert.Contains(
            clientLog,
            line => line.StartsWith("Lost the connection to AutoCAD", StringComparison.Ordinal)
                || line == "AutoCAD closed the connection.");
        AssertError(ErrorCode.ConnectionLost, await pending);
        await cancelled.Task.WaitAsync(token);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => SendAsync(client, 2, token));
        await client.DisposeAsync();
        Assert.Equal(1, searches);
    }

    // The server has 2 seconds to stop.
    [Theory(Timeout = LimitMs)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_the_client_stops_connecting(bool duringHandshake)
    {
        var token = TestContext.Current.CancellationToken;
        var client = NewClient();
        await using var pipe = duringHandshake ? NewPluginPipe() : null;
        var pending = SendAsync(client, 1, token);
        await (pipe?.WaitForConnectionAsync(token) ?? Task.Delay(300, token));

        var time = Stopwatch.StartNew();
        await client.DisposeAsync();

        AssertError(ErrorCode.NotReady, await pending);
        Assert.InRange(time.Elapsed.TotalSeconds, 0, 1);
    }

    [Fact]
    public async Task A_client_that_never_connected_can_be_closed()
    {
        await NewClient().DisposeAsync();
        Assert.Equal(0, searches);
    }

    // Like an AutoCAD run as administrator, when the server isn't.
    [Fact(Timeout = LimitMs)]
    public async Task A_pipe_that_refuses_access_gives_a_clear_error()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows pipes have these permissions.");
            return;
        }

        var token = TestContext.Current.CancellationToken;
        var onlySystem = new PipeSecurity();
        onlySystem.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        await using var pipe = NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, onlySystem);
        await using var client = NewClient();

        var message = AssertError(ErrorCode.NotReady, await SendAsync(client, 1, token));

        Assert.Contains("run as administrator", message, StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_search_finds_real_hosts_as_they_start_and_stop()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows has a list of pipes.");
            return;
        }

        var token = TestContext.Current.CancellationToken;
        var prefix = pipeName + ".";
        string? wanted = null;
        string Find() => OperatingSystem.IsWindows() ? PipeNames.Find(prefix, wanted) : throw new UnreachableException();
        Handler Answer(int processId) => (request, _, _) =>
            Task.FromResult(PipeHostTests.Echo(request) with { Result = JsonSerializer.SerializeToElement(processId) });
        PipeHost StartProcess(int processId)
        {
            var host = new PipeHost($"{prefix}{processId}", PipeHostTests.Ack, Answer(processId), hostLog.Enqueue);
            host.Start();
            return host;
        }

        await using var none = NewClient(Find);
        Assert.Contains("not running", AssertError(ErrorCode.NotReady, await SendAsync(none, 0, token)), StringComparison.Ordinal);

        // The same client finds the host that started after it.
        await using var first = StartProcess(11);
        AssertEcho(11, await SendAsync(none, 0, token));

        await using var second = StartProcess(22);
        await using var several = NewClient(Find);
        Assert.Contains("11, 22", AssertError(ErrorCode.NotReady, await SendAsync(several, 0, token)), StringComparison.Ordinal);

        wanted = "22";
        AssertEcho(22, await SendAsync(several, 0, token));

        // The first client keeps its connection.
        AssertEcho(11, await SendAsync(none, 0, token));

        // When its AutoCAD closes, it uses the only one left.
        wanted = null;
        await first.DisposeAsync();
        AssertEcho(22, await SendUntilClosedAsync(none, token));

        // But not if the variable has the ID of the closed one.
        wanted = "11";
        await using var strict = NewClient(Find);
        Assert.Contains(
            "AUTOCAD_MCP_PID is \"11\"",
            AssertError(ErrorCode.NotReady, await SendAsync(strict, 0, token)),
            StringComparison.Ordinal);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ProtocolException NotFound() => new(ErrorCode.NotReady, NotRunning);

    // Not cancel.Register(): if the handler ends first, its registration is removed and never runs.
    private static async Task<Response> UntilCancelled(TaskCompletionSource cancelled, CancellationToken cancel)
    {
        try
        {
            return await PipeHostTests.Never(cancel);
        }
        finally
        {
            cancelled.SetResult();
        }
    }

    private static byte[] Frame(Message message)
    {
        var json = message.ToJson();
        return [.. BitConverter.GetBytes(json.Length), .. json];
    }

    private static Task<Response> SendAsync(
        PipeClient client,
        int value,
        CancellationToken token,
        int timeoutMs = NeverMs,
        IProgress<Progress>? progress = null) =>
        client.SendAsync("echo", JsonSerializer.SerializeToElement(value), null, timeoutMs, progress, token);

    // The client can take an instant to see that a host has closed the connection.
    private static async Task<Response> SendUntilClosedAsync(PipeClient client, CancellationToken token)
    {
        while (true)
        {
            var answer = await SendAsync(client, 0, token);
            if (answer.Error?.Message.Contains("lost", StringComparison.Ordinal) != true)
            {
                return answer;
            }
        }
    }

    private static void AssertEcho(int value, Response response)
    {
        Assert.Null(response.Error);
        Assert.Equal(value, response.Result?.GetInt32());
    }

    private static string AssertError(ErrorCode code, Response response)
    {
        Assert.Null(response.Result);
        Assert.NotNull(response.Error);
        Assert.Equal(code, response.Error.Code);
        return response.Error.Message;
    }

    private static async Task<MessageConnection> AcceptAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        await pipe.WaitForConnectionAsync(token);
        var connection = new MessageConnection(pipe);
        await Handshake.AcceptAsync(connection, PipeHostTests.Ack, token);
        return connection;
    }

    private Task<MessageConnection> AcceptAsync(CancellationToken token) => AcceptAsync(NewPluginPipe(), token);

    private NamedPipeServerStream NewPluginPipe() => new(
        pipeName,
        PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private PipeClient NewClient(Func<string>? findPipe = null) => new(
        () =>
        {
            Interlocked.Increment(ref searches);
            return findPipe is null ? pipeName : findPipe();
        },
        PipeHostTests.Hello,
        clientLog.Enqueue);

    private PipeHost Start(Handler handler, HelloAck? ack = null, TimeProvider? time = null)
    {
        extraPipe ??= PipeHostTests.OpenExtraPipe(pipeName);
        var host = new PipeHost(pipeName, ack ?? PipeHostTests.Ack, handler, hostLog.Enqueue, time);
        host.Start();
        return host;
    }

    private sealed class Updates(Action? onReport = null) : IProgress<Progress>
    {
        public ConcurrentQueue<(int Done, int Total)> Received { get; } = new();

        public void Report(Progress value)
        {
            Received.Enqueue((value.Done, value.Total));
            onReport?.Invoke();
        }
    }
}
