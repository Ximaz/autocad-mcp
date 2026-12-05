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

public sealed class PipeHostTests : IDisposable
{
    private const int LimitMs = 20_000;
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    internal static readonly HelloAck Ack = new()
    {
        ProtocolVersion = Handshake.ProtocolVersion,
        PluginVersion = "0.1.0",
        AutocadVersion = "25.1s (LMS Tech)",
        Locale = "FR",
        Methods = ["echo"],
    };

    private static readonly Dictionary<string, (Handler Handler, string Error)> BrokenHandlers = new()
    {
        ["throws at once"] = ((_, _, _) => throw new InvalidOperationException("broken"), "InvalidOperationException: broken"),
        ["throws later"] = (
            async (_, _, _) =>
            {
                await Task.Yield();
                throw new InvalidOperationException("broken");
            },
            "InvalidOperationException: broken"),
        ["cancels itself"] = ((_, _, _) => throw new OperationCanceledException("broken"), "OperationCanceledException: broken"),
        ["returns no task"] = ((_, _, _) => null!, "NullReferenceException: "),
        ["returns no response"] = ((_, _, _) => Task.FromResult<Response>(null!), "NullReferenceException: "),
        ["returns invalid JSON"] = (
            (_, _, _) => Task.FromResult(new Response { Id = 1, Result = default(JsonElement) }), "InvalidOperationException: "),
    };

    // .NET's error message has the unknown type: "Read unrecognized type discriminator id 'SECRET'".
    private static readonly byte[] SecretFrame = [17, 0, 0, 0, .. "{\"type\":\"SECRET\"}"u8];

    // Short: on macOS, the name is part of a path limited to 104 characters.
    private readonly string pipeName = $"amcp-{Guid.NewGuid():N}";
    private readonly ConcurrentQueue<string> log = new();
    private NamedPipeServerStream? extraPipe;

    public static TheoryData<string> BrokenHandlerNames() => [.. BrokenHandlers.Keys];

    public void Dispose() => extraPipe?.Dispose();

    // The thread shows that Start() created the pipes itself, so they exist when it returns.
    [Fact(Timeout = LimitMs)]
    public async Task Start_creates_the_pipes_itself_and_only_logs_errors()
    {
        var token = TestContext.Current.CancellationToken;
        var threads = new ConcurrentQueue<int>();
        const string notAllowed = "anonymous";
        await using var host = new PipeHost(
            notAllowed, Ack, EchoHandler, _ => threads.Enqueue(Environment.CurrentManagedThreadId));

        host.Start();

        Assert.Equal(
            Enumerable.Repeat(Environment.CurrentManagedThreadId, PipeHost.MaxConnections),
            threads.Take(PipeHost.MaxConnections));

        // Stopping doesn't wait for the next try, 1 second later.
        var time = Stopwatch.StartNew();
        await host.DisposeAsync().AsTask().WaitAsync(token);
        Assert.InRange(time.Elapsed.TotalSeconds, 0, 0.8);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_request_gets_the_answer_of_the_handler_with_its_own_id()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start((request, _, _) => Task.FromResult(new Response { Id = 999, Result = request.Params }));
        await using var client = await ConnectAsync(token);

        await client.Connection.WriteAsync(Request(7), token);

        AssertEcho(7, await client.Connection.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Four_clients_are_served_at_once_and_a_fifth_waits_for_one_to_leave()
    {
        var token = TestContext.Current.CancellationToken;
        var arrived = 0;
        var allArrived = new TaskCompletionSource();
        await using var host = Start(async (request, _, _) =>
        {
            if (Interlocked.Increment(ref arrived) == PipeHost.MaxConnections)
            {
                allArrived.SetResult();
            }

            await allArrived.Task;
            return Echo(request);
        });
        var clients = new List<Client>();
        for (var i = 0; i < PipeHost.MaxConnections; i++)
        {
            clients.Add(await ConnectAsync(token));
            await clients[i].Connection.WriteAsync(Request(i), token);
        }

        for (var i = 0; i < clients.Count; i++)
        {
            AssertEcho(i, await clients[i].Connection.ReadAsync(token));
        }

        var fifth = ConnectAsync(token);
        await Task.Delay(500, token);
        Assert.False(fifth.IsCompleted);

        await clients[0].DisposeAsync();
        await using var late = await fifth;
        await late.Connection.WriteAsync(Request(5), token);
        AssertEcho(5, await late.Connection.ReadAsync(token));

        foreach (var client in clients)
        {
            await client.DisposeAsync();
        }
    }

    // For MCPSTATUS (PLG-06). A client counts once its pipe is open, before the handshake.
    [Fact(Timeout = LimitMs)]
    public async Task Clients_counts_the_connected_clients()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(EchoHandler);
        Assert.Equal(0, host.Clients);

        var first = await ConnectAsync(token);
        await using (await OpenAsync(token))
        {
            await UntilAsync(() => host.Clients == 2, token);
        }

        await first.DisposeAsync();
        await UntilAsync(() => host.Clients == 0, token);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_slow_request_does_not_delay_the_next_one()
    {
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource();
        await using var host = Start(async (request, _, _) =>
        {
            if (request.Id == 1)
            {
                await release.Task;
            }

            return Echo(request);
        });
        await using var client = await ConnectAsync(token);

        await client.Connection.WriteAsync(Request(1), token);
        await client.Connection.WriteAsync(Request(2), token);
        AssertEcho(2, await client.Connection.ReadAsync(token));

        release.SetResult();
        AssertEcho(1, await client.Connection.ReadAsync(token));
    }

    [Theory(Timeout = LimitMs)]
    [MemberData(nameof(BrokenHandlerNames))]
    public async Task A_broken_handler_gives_an_error_and_the_next_request_works(string name)
    {
        var token = TestContext.Current.CancellationToken;
        var (broken, error) = BrokenHandlers[name];
        await using var host = Start((request, cancel, progress) =>
            request.Id == 1 ? broken(request, cancel, progress) : Task.FromResult(Echo(request)));
        await using var client = await ConnectAsync(token);

        await client.Connection.WriteAsync(Request(1), token);
        var response = AssertError(1, ErrorCode.HandlerFailed, await client.Connection.ReadAsync(token));
        Assert.StartsWith(error, response.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", response.Message, StringComparison.Ordinal);

        await client.Connection.WriteAsync(Request(2), token);
        AssertEcho(2, await client.Connection.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_log_has_the_stack_trace_of_a_broken_handler_but_not_its_message()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(async (_, _, _) =>
        {
            await Task.Yield();
            return ExceptionTextTests.Throw<Response>();
        });
        await using var client = await ConnectAsync(token);

        await client.Connection.WriteAsync(Request(1), token);

        Assert.Equal(
            "InvalidOperationException: SECRET",
            AssertError(1, ErrorCode.HandlerFailed, await client.Connection.ReadAsync(token)).Message);
        ExceptionTextTests.AssertLogged(Assert.Single(log, line => line.StartsWith("Request 1 failed: ", StringComparison.Ordinal)));
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_answer_that_cannot_be_sent_is_logged_without_the_message()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(BrokenHandlers["returns invalid JSON"].Handler);
        await using var client = await ConnectAsync(token);

        await client.Connection.WriteAsync(Request(1), token);
        var error = AssertError(1, ErrorCode.HandlerFailed, await client.Connection.ReadAsync(token));

        // .NET's message, which the client gets, stands for a secret one.
        var message = error.Message["InvalidOperationException: ".Length..];
        Assert.NotEmpty(message);
        var line = Assert.Single(log, line => line.StartsWith("Could not send the answer to request 1: ", StringComparison.Ordinal));
        Assert.Contains("System.InvalidOperationException" + Environment.NewLine + "   at ", line, StringComparison.Ordinal);
        Assert.DoesNotContain(message, line, StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_answer_that_is_too_large_gives_an_error_and_the_next_request_works()
    {
        var token = TestContext.Current.CancellationToken;
        var tooLarge = JsonSerializer.SerializeToElement(new string('a', MessageConnection.MaxPayloadSize));
        await using var host = Start((request, _, _) =>
            Task.FromResult(request.Id == 1 ? new Response { Id = 1, Result = tooLarge } : Echo(request)));
        await using var client = await ConnectAsync(token);

        await client.Connection.WriteAsync(Request(1), token);
        AssertError(1, ErrorCode.FrameTooLarge, await client.Connection.ReadAsync(token));

        await client.Connection.WriteAsync(Request(2), token);
        AssertEcho(2, await client.Connection.ReadAsync(token));
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_timeout_that_is_not_positive_is_refused_without_calling_the_handler(int timeoutMs)
    {
        var token = TestContext.Current.CancellationToken;
        var calls = 0;
        await using var host = Start((request, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(Echo(request));
        });
        await using var client = await ConnectAsync(token);

        await client.Connection.WriteAsync(Request(1) with { TimeoutMs = timeoutMs }, token);

        AssertError(1, ErrorCode.InvalidArguments, await client.Connection.ReadAsync(token));
        Assert.Equal(0, calls);
    }

    // Twice as many as the listeners, so losing even one of them would show.
    [Theory(Timeout = LimitMs)]
    [InlineData(new byte[] { 5, 0 })]
    [InlineData(new byte[] { 5, 0, 0, 0, 1 })]
    [InlineData(new byte[] { 0, 0, 0, 0 })]
    [InlineData(new byte[] { 255, 255, 255, 255 })]
    public async Task Broken_clients_do_not_stop_the_host(byte[] bytes)
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(EchoHandler);

        for (var i = 0; i < PipeHost.MaxConnections; i++)
        {
            await using var afterHello = await ConnectAsync(token);
            await afterHello.Pipe.WriteAsync(bytes, token);
            await using var beforeHello = await OpenAsync(token);
            await beforeHello.Pipe.WriteAsync(bytes, token);
        }

        await AssertAllListenersWork(token);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Another_version_is_refused_and_the_host_keeps_listening()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(EchoHandler);

        for (var i = 0; i < 2 * PipeHost.MaxConnections; i++)
        {
            await using var client = await OpenAsync(token);
            await client.Connection.WriteAsync(Hello with { ProtocolVersion = Handshake.ProtocolVersion + 1 }, token);
            var ack = Assert.IsType<HelloAck>(await client.Connection.ReadAsync(token));
            Assert.Equal(ErrorCode.VersionMismatch, ack.Error?.Code);
            Assert.Null(await client.Connection.ReadAsync(token));
        }

        await AssertAllListenersWork(token);
    }

    // The client keeps its end open: Windows then still counts the closed connection.
    [Fact(Timeout = LimitMs)]
    public async Task Refused_clients_that_stay_do_not_take_the_places_of_others()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(EchoHandler);
        var refused = new List<Client>();
        for (var i = 0; i < PipeHost.MaxConnections; i++)
        {
            refused.Add(await OpenAsync(token));
            await refused[i].Connection.WriteAsync(Request(1), token);
            Assert.Equal(0, await refused[i].Pipe.ReadAsync(new byte[1], token));
        }

        await AssertAllListenersWork(token);

        foreach (var client in refused)
        {
            await client.DisposeAsync();
        }
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_invalid_message_is_ignored_and_the_next_request_works()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(EchoHandler);
        await using var client = await ConnectAsync(token);

        await client.Pipe.WriteAsync(SecretFrame, token);
        await client.Connection.WriteAsync(Request(1), token);

        AssertEcho(1, await client.Connection.ReadAsync(token));
        var line = Assert.Single(log, line => line.StartsWith("Ignored an invalid message: System.Text.Json.JsonException", StringComparison.Ordinal));
        Assert.DoesNotContain(ExceptionTextTests.Secret, line, StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_invalid_hello_closes_the_connection_and_is_logged_without_the_message()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(EchoHandler);
        await using var client = await OpenAsync(token);

        await client.Pipe.WriteAsync(SecretFrame, token);

        Assert.Null(await client.Connection.ReadAsync(token));

        // The connection is closed before the line is logged. The listener logs it before it
        // accepts another client.
        await AssertAllListenersWork(token);
        var line = Assert.Single(log, line => line.StartsWith("Closed a connection: System.Text.Json.JsonException", StringComparison.Ordinal));
        Assert.DoesNotContain(ExceptionTextTests.Secret, line, StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Messages_that_only_the_host_can_send_close_the_connection()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(EchoHandler);
        Message[] messages =
        [
            Hello, Ack, new Response { Id = 1 }, new ProgressMessage { Id = 1, Progress = new Progress { Done = 1, Total = 1 } },
        ];

        foreach (var message in messages)
        {
            await using var client = await ConnectAsync(token);
            await client.Connection.WriteAsync(message, token);
            Assert.Null(await client.Connection.ReadAsync(token));
        }
    }

    [Fact(Timeout = LimitMs)]
    public async Task Using_the_id_of_a_running_request_closes_the_connection()
    {
        var token = TestContext.Current.CancellationToken;
        var calls = 0;
        await using var host = Start((_, cancel, _) =>
        {
            Interlocked.Increment(ref calls);
            return Never(cancel);
        });
        await using var client = await ConnectAsync(token);

        await client.Connection.WriteAsync(Request(1), token);
        await client.Connection.WriteAsync(Request(1), token);

        AssertError(1, ErrorCode.Cancelled, await client.Connection.ReadAsync(token));
        Assert.Null(await client.Connection.ReadAsync(token));
        Assert.InRange(calls, 0, 1);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Cancel_only_stops_its_own_request()
    {
        var token = TestContext.Current.CancellationToken;
        var tokens = new ConcurrentDictionary<long, CancellationToken>();
        var started = new CountdownEvent(2);
        await using var host = Start((request, cancel, _) =>
        {
            tokens[request.Id] = cancel;
            if (request.Id > 2)
            {
                return Task.FromResult(Echo(request));
            }

            started.Signal();
            return Never(cancel);
        });
        await using var client = await ConnectAsync(token);
        await client.Connection.WriteAsync(Request(1), token);
        await client.Connection.WriteAsync(Request(2), token);
        await Task.Run(() => started.Wait(token), token);

        await client.Connection.WriteAsync(new Cancel { Id = 99 }, token);
        await client.Connection.WriteAsync(new Cancel { Id = 1 }, token);
        AssertError(1, ErrorCode.Cancelled, await client.Connection.ReadAsync(token));
        Assert.False(tokens[2].IsCancellationRequested);

        // The same ID can be used again once it has its answer.
        await client.Connection.WriteAsync(Request(3), token);
        AssertEcho(3, await client.Connection.ReadAsync(token));
        await client.Connection.WriteAsync(Request(3), token);
        AssertEcho(3, await client.Connection.ReadAsync(token));
        started.Dispose();
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_cancelled_request_can_still_give_its_result()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start(async (request, cancel, _) =>
        {
            await Task.Delay(Timeout.Infinite, cancel).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return Echo(request);
        });
        await using var client = await ConnectAsync(token);

        await client.Connection.WriteAsync(Request(1), token);
        await client.Connection.WriteAsync(new Cancel { Id = 1 }, token);

        AssertEcho(1, await client.Connection.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_handler_that_blocks_its_thread_can_be_cancelled()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = Start((request, cancel, _) =>
        {
            using var stop = new ManualResetEventSlim();
            using var registration = cancel.Register(stop.Set);
            stop.Wait(LimitMs, CancellationToken.None);
            return Task.FromResult(Echo(request));
        });
        await using var client = await ConnectAsync(token);

        await client.Connection.WriteAsync(Request(1), token);
        await client.Connection.WriteAsync(new Cancel { Id = 1 }, token);

        AssertEcho(1, await client.Connection.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_error_in_the_cancellation_code_of_a_handler_does_not_close_the_connection()
    {
        var token = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource();
        await using var host = Start(async (request, cancel, _) =>
        {
            if (request.Id == 1)
            {
                cancel.Register(() => throw new InvalidOperationException("broken"));
                started.SetResult();
                await Never(cancel);
            }

            return Echo(request);
        });
        await using var client = await ConnectAsync(token);
        await client.Connection.WriteAsync(Request(1), token);
        await started.Task.WaitAsync(token);

        await client.Connection.WriteAsync(new Cancel { Id = 1 }, token);
        AssertError(1, ErrorCode.Cancelled, await client.Connection.ReadAsync(token));

        await client.Connection.WriteAsync(Request(2), token);
        AssertEcho(2, await client.Connection.ReadAsync(token));
    }

    // The clock doesn't move, so each request sends its first update and its last one.
    [Fact(Timeout = LimitMs)]
    public async Task Progress_arrives_in_order_and_stops_with_the_answer()
    {
        var token = TestContext.Current.CancellationToken;
        IProgress<Progress>? late = null;
        await using var host = Start(
            (request, _, progress) =>
            {
                late?.Report(new Progress { Done = 99, Total = 99 });
                late = progress;
                for (var i = 1; i <= 20; i++)
                {
                    progress.Report(new Progress { Done = i, Total = 20 });
                }

                return Task.FromResult(Echo(request));
            },
            new LogFileTests.Clock());
        await using var client = await ConnectAsync(token);

        // The second request reports progress for the first one, which must not be sent.
        for (var id = 1; id <= 2; id++)
        {
            await client.Connection.WriteAsync(Request(id), token);
            foreach (var done in new[] { 1, 20 })
            {
                var expected = new ProgressMessage { Id = id, Progress = new Progress { Done = done, Total = 20 } };
                Assert.Equal(expected, await client.Connection.ReadAsync(token));
            }

            AssertEcho(id, await client.Connection.ReadAsync(token));
        }
    }

    // PROTO-06: 1,000 updates in 2 s give one update every 500 ms, then the last one.
    [Fact(Timeout = LimitMs)]
    public async Task Progress_is_sent_at_most_every_500_ms_and_always_at_the_end()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new LogFileTests.Clock();
        await using var host = Start(
            (request, _, progress) =>
            {
                for (var i = 1; i <= 1000; i++)
                {
                    clock.UtcNow += TimeSpan.FromMilliseconds(2);
                    progress.Report(new Progress { Done = i, Total = 1000 });
                }

                return Task.FromResult(Echo(request));
            },
            clock);
        await using var client = await ConnectAsync(token);

        await client.Connection.WriteAsync(Request(1), token);

        // At 2 ms, 502 ms, 1,002 ms and 1,502 ms, then the last one at 2,000 ms.
        foreach (var done in new[] { 1, 251, 501, 751, 1000 })
        {
            var expected = new ProgressMessage { Id = 1, Progress = new Progress { Done = done, Total = 1000 } };
            Assert.Equal(expected, await client.Connection.ReadAsync(token));
        }

        AssertEcho(1, await client.Connection.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_client_that_leaves_cancels_its_requests()
    {
        var token = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        await using var host = Start(async (request, cancel, _) =>
        {
            using var registration = cancel.Register(cancelled.SetResult);
            started.SetResult();
            await cancelled.Task;
            return Echo(request);
        });
        var client = await ConnectAsync(token);
        await client.Connection.WriteAsync(Request(1), token);
        await started.Task.WaitAsync(token);

        await client.DisposeAsync();

        await cancelled.Task.WaitAsync(token);
    }

    // Like a handler waiting for AutoCAD's main thread, which is busy stopping the host.
    [Fact(Timeout = LimitMs)]
    public async Task Stopping_answers_pending_requests_without_waiting_for_their_handlers()
    {
        var token = TestContext.Current.CancellationToken;
        var tokens = new ConcurrentBag<CancellationToken>();
        var release = new TaskCompletionSource();
        var started = new CountdownEvent(2);
        var host = Start(async (request, cancel, _) =>
        {
            tokens.Add(cancel);
            started.Signal();
            await release.Task;
            return Echo(request);
        });
        await using var client = await ConnectAsync(token);
        await client.Connection.WriteAsync(Request(1), token);
        await client.Connection.WriteAsync(Request(2), token);
        await Task.Run(() => started.Wait(token), token);

        var stop = host.DisposeAsync().AsTask();
        var answers = new[] { await client.Connection.ReadAsync(token), await client.Connection.ReadAsync(token) };

        Assert.Equal([1, 2], answers.Select(a => Assert.IsType<Response>(a).Id).Order());
        Assert.All(answers, a => Assert.Equal(ErrorCode.Cancelled, ((Response)a!).Error?.Code));
        Assert.Null(await client.Connection.ReadAsync(token));
        await stop;
        Assert.All(tokens, t => Assert.True(t.IsCancellationRequested));

        release.SetResult();
        await host.DisposeAsync();
        if (extraPipe is not null)
        {
            await extraPipe.DisposeAsync();
        }

        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, Options);
        await Assert.ThrowsAsync<TimeoutException>(() => pipe.ConnectAsync(200, token));
        started.Dispose();
    }

    [Fact(Timeout = LimitMs)]
    public async Task Stopping_takes_less_than_2_seconds_even_if_a_client_never_reads()
    {
        var token = TestContext.Current.CancellationToken;
        var tooBigForTheBuffer = JsonSerializer.SerializeToElement(new string('a', 8 * 1024 * 1024));
        var started = new TaskCompletionSource();
        var host = Start((request, cancel, _) =>
        {
            if (request.Id == 1)
            {
                return Task.FromResult(new Response { Id = 1, Result = tooBigForTheBuffer });
            }

            started.SetResult();
            return Never(cancel, ignore: true);
        });
        await using var client = await ConnectAsync(token);
        await client.Connection.WriteAsync(Request(1), token);
        await Task.Delay(500, token);
        await client.Connection.WriteAsync(Request(2), token);
        await started.Task.WaitAsync(token);

        // The answer to request 2 waits behind the big one, until the 1-second limit.
        var time = Stopwatch.StartNew();
        await host.DisposeAsync();
        Assert.InRange(time.Elapsed.TotalSeconds, 0.9, 2);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Stopping_does_not_wait_for_a_silent_client()
    {
        var token = TestContext.Current.CancellationToken;
        var host = Start(EchoHandler);
        await using var silent = await OpenAsync(token);
        await using var connected = await ConnectAsync(token);

        var time = Stopwatch.StartNew();
        await host.DisposeAsync();

        Assert.InRange(time.Elapsed.TotalSeconds, 0, 2);
        Assert.Null(await connected.Connection.ReadAsync(token));
    }

    [Fact]
    public async Task A_host_that_was_never_started_can_be_stopped() =>
        await new PipeHost(pipeName, Ack, EchoHandler, log.Enqueue).DisposeAsync();

    // The handlers finish just as the host stops.
    [Fact(Timeout = LimitMs)]
    public async Task No_request_is_answered_twice()
    {
        var token = TestContext.Current.CancellationToken;
        for (var round = 0; round < 20; round++)
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var host = Start(async (request, _, _) =>
            {
                await release.Task;
                return Echo(request);
            });
            await using var client = await ConnectAsync(token);
            for (var id = 0; id < 20; id++)
            {
                await client.Connection.WriteAsync(Request(id), token);
            }

            var ids = ReadIdsAsync(client.Connection, token);
            release.SetResult();
            await host.DisposeAsync();

            var received = await ids;
            Assert.Equal(received.Distinct(), received);
        }
    }

    [Fact(Timeout = LimitMs)]
    public async Task Only_the_current_user_can_open_the_pipe()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows pipes have these permissions.");
            return;
        }

        var token = TestContext.Current.CancellationToken;
        await using var host = Start(EchoHandler);
        await using var client = await ConnectAsync(token);
        using var identity = WindowsIdentity.GetCurrent();

        // For a program run as administrator, the owner is the Administrators group.
        var rules = client.Pipe.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
        var rule = Assert.IsType<PipeAccessRule>(Assert.Single(rules.Cast<AuthorizationRule>()));
        Assert.Equal(identity.Owner, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
    }

    [Fact]
    public void Pipe_names_have_the_user_and_the_process()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows has user SIDs.");
            return;
        }

        using var identity = WindowsIdentity.GetCurrent();
        Assert.StartsWith("S-1-5-", identity.User?.Value, StringComparison.Ordinal);
        Assert.Equal($"autocad-mcp.{identity.User?.Value}.1234", PipeNames.ForProcess(1234));
    }

    internal static Hello Hello { get; } =
        new() { ProtocolVersion = Handshake.ProtocolVersion, ClientName = "server", ClientVersion = "0.1.0" };

    internal static Task<Response> EchoHandler(Request request, CancellationToken cancel, IProgress<Progress> progress) =>
        Task.FromResult(Echo(request));

    internal static Response Echo(Request request) => new() { Id = request.Id, Result = request.Params };

    internal static async Task<Response> Never(CancellationToken cancel, bool ignore = false)
    {
        await Task.Delay(Timeout.Infinite, ignore ? CancellationToken.None : cancel);
        throw new UnreachableException();
    }

    // The host sees connections and disconnections a moment after the client.
    private static async Task UntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
        {
            await Task.Delay(10, token);
        }
    }

    private static Request Request(long id) =>
        new() { Id = id, Method = "echo", Params = JsonSerializer.SerializeToElement(id), TimeoutMs = 1000 };

    private static void AssertEcho(long id, Message? message)
    {
        var response = Assert.IsType<Response>(message);
        Assert.Null(response.Error);
        Assert.Equal((id, id), (response.Id, response.Result?.GetInt64()));
    }

    private static ProtocolError AssertError(long id, ErrorCode code, Message? message)
    {
        var response = Assert.IsType<Response>(message);
        Assert.Null(response.Result);
        Assert.NotNull(response.Error);
        Assert.Equal((id, code), (response.Id, response.Error.Code));
        return response.Error;
    }

    private static async Task<List<long>> ReadIdsAsync(MessageConnection connection, CancellationToken token)
    {
        var ids = new List<long>();
        try
        {
            while (await connection.ReadAsync(token) is Response response)
            {
                ids.Add(response.Id);
            }
        }
        catch (EndOfStreamException)
        {
            // Stopping can cut an answer that was being sent.
        }

        return ids;
    }

    // Except on Windows, .NET drops the waiting clients if every listener is closed at once,
    // even for an instant. This extra pipe prevents that, and never accepts a client itself.
    // On Windows, clients could connect to it.
    internal static NamedPipeServerStream? OpenExtraPipe(string pipeName) =>
        OperatingSystem.IsWindows()
            ? null
            : new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                Options);

    private PipeHost Start(Handler handler, TimeProvider? time = null)
    {
        extraPipe ??= OpenExtraPipe(pipeName);
        var host = new PipeHost(pipeName, Ack, handler, log.Enqueue, time);
        host.Start();
        return host;
    }

    private async Task AssertAllListenersWork(CancellationToken token)
    {
        var clients = new List<Client>();
        for (var i = 0; i < PipeHost.MaxConnections; i++)
        {
            clients.Add(await ConnectAsync(token));
        }

        foreach (var client in clients)
        {
            await client.Connection.WriteAsync(Request(1), token);
            AssertEcho(1, await client.Connection.ReadAsync(token));
            await client.DisposeAsync();
        }
    }

    private async Task<Client> ConnectAsync(CancellationToken token)
    {
        var client = await OpenAsync(token);
        await Handshake.ConnectAsync(client.Connection, Hello, token);
        return client;
    }

    private async Task<Client> OpenAsync(CancellationToken token)
    {
        var client = new Client(pipeName);
        await client.Pipe.ConnectAsync(LimitMs, token);
        return client;
    }

    private sealed class Client : IAsyncDisposable
    {
        public Client(string pipeName)
        {
            Pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, Options);
            Connection = new MessageConnection(Pipe);
        }

        public NamedPipeClientStream Pipe { get; }
        public MessageConnection Connection { get; }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }
}
