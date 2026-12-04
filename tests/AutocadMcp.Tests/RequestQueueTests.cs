using System.Collections.Concurrent;
using System.Text.Json;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

// Most tests play the main thread themselves, by calling RunNext.
public sealed class RequestQueueTests
{
    private const int LimitMs = 30_000;
    private const int NeverMs = 600_000;

    private readonly RequestQueue queue;
    private readonly List<string> ran = [];
    private bool ready = true;
    private int readyChecks;
    private int wakes;

    public RequestQueueTests() => queue = new RequestQueue(
        () =>
        {
            readyChecks++;
            return ready;
        },
        () => Interlocked.Increment(ref wakes));

    [Fact(Timeout = LimitMs)]
    public async Task Requests_run_in_order_and_one_per_call()
    {
        var token = TestContext.Current.CancellationToken;
        var first = queue.RunAsync(NewRequest(1), Log("first", 1), token);
        var second = queue.RunAsync(NewRequest(2), Log("second", 2), token);
        Assert.Empty(ran);
        Assert.Equal(2, wakes);

        queue.RunNext();

        Assert.Equal(["first"], ran);
        Assert.Equal(1, (await first).Id);
        Assert.False(second.IsCompleted);
        Assert.Equal(3, wakes);

        queue.RunNext();

        Assert.Equal(["first", "second"], ran);
        Assert.Equal(2, (await second).Id);

        // Nothing is left, so there is nothing to wake AutoCAD for.
        Assert.Equal(3, wakes);
    }

    // For MCPSTATUS (PLG-06).
    [Fact(Timeout = LimitMs)]
    public async Task Count_has_the_waiting_and_running_requests_but_not_those_that_gave_up()
    {
        var token = TestContext.Current.CancellationToken;
        ready = false;
        Assert.Equal(ErrorCode.Busy, (await queue.RunAsync(NewRequest(1, timeoutMs: 1), Log("gave up", 1), token)).Error?.Code);
        var steps = 0;
        var twoSteps = queue.RunAsync(NewRequest(2), () => ++steps == 2 ? NewResponse(2) : null, token);
        var last = queue.RunAsync(NewRequest(3), Log("last", 3), token);
        Assert.Equal(2, queue.Count);

        ready = true;
        queue.RunNext();
        Assert.Equal(2, queue.Count);

        queue.RunNext();
        await twoSteps;
        Assert.Equal(1, queue.Count);

        queue.RunNext();
        await last;
        Assert.Equal(0, queue.Count);
        Assert.Equal(["last"], ran);
    }

    [Fact]
    public void An_empty_queue_does_nothing()
    {
        queue.RunNext();

        Assert.Equal(0, readyChecks);
        Assert.Equal(0, wakes);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Requests_wait_without_polling_until_autocad_is_ready()
    {
        ready = false;
        var answer = queue.RunAsync(NewRequest(1), Log("request", 1), TestContext.Current.CancellationToken);

        queue.RunNext();
        queue.RunNext();
        Assert.Empty(ran);
        Assert.Equal(1, wakes);

        ready = true;
        queue.RunNext();

        Assert.Equal(1, (await answer).Id);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_request_that_waits_too_long_is_busy_and_never_runs()
    {
        var token = TestContext.Current.CancellationToken;
        ready = false;

        // Like when a dialog is open, nothing calls RunNext.
        var answer = await queue.RunAsync(NewRequest(7, timeoutMs: 50), Log("late", 7), token);

        Assert.Equal(7, answer.Id);
        Assert.Equal(ErrorCode.Busy, answer.Error?.Code);
        Assert.Equal(
            "AutoCAD is busy: a command or a dialog is open, or another request is running. This request did not run.",
            answer.Error?.Message);

        // The same call skips it and runs the next one.
        ready = true;
        var next = queue.RunAsync(NewRequest(8), Log("next", 8), token);
        queue.RunNext();
        Assert.Equal(["next"], ran);
        Assert.Equal(8, (await next).Id);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_request_that_is_cancelled_before_it_starts_never_runs()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var answer = queue.RunAsync(NewRequest(1), Log("cancelled", 1), cancel.Token);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer);
        queue.RunNext();
        Assert.Empty(ran);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_started_request_keeps_its_own_answer(bool cancelled)
    {
        using var cancel = new CancellationTokenSource();
        var finish = false;
        var answer = queue.RunAsync(
            NewRequest(1, cancelled ? NeverMs : 50), () => finish ? NewResponse(1) : null, cancel.Token);
        queue.RunNext();

        if (cancelled)
        {
            await cancel.CancelAsync();
        }

        // Much longer than its time limit.
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(answer.IsCompleted);

        finish = true;
        queue.RunNext();

        var response = await answer;
        Assert.Equal(1, response.Id);
        Assert.Null(response.Error);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Each_step_waits_its_turn_and_nothing_else_runs_in_between()
    {
        var token = TestContext.Current.CancellationToken;
        var steps = 0;
        var sliced = queue.RunAsync(
            NewRequest(1),
            () =>
            {
                ran.Add($"step {++steps}");
                return steps == 3 ? NewResponse(1) : null;
            },
            token);
        var other = queue.RunAsync(NewRequest(2), Log("other", 2), token);

        queue.RunNext();
        Assert.Equal(["step 1"], ran);
        Assert.Equal(3, wakes);

        // The user opened a dialog.
        ready = false;
        queue.RunNext();
        Assert.Equal(["step 1"], ran);
        Assert.Equal(3, wakes);

        ready = true;
        queue.RunNext();
        queue.RunNext();
        Assert.Equal(1, (await sliced).Id);
        Assert.False(other.IsCompleted);

        queue.RunNext();
        Assert.Equal(["step 1", "step 2", "step 3", "other"], ran);
        Assert.Equal(2, (await other).Id);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_last_waiting_request_still_gets_its_next_steps()
    {
        var steps = 0;
        var answer = queue.RunAsync(
            NewRequest(1), () => ++steps == 2 ? NewResponse(1) : null, TestContext.Current.CancellationToken);

        queue.RunNext();

        // Nothing else is waiting, but AutoCAD must still call again.
        Assert.Equal(2, wakes);
        queue.RunNext();
        Assert.Equal(1, (await answer).Id);
        Assert.Equal(2, wakes);
    }

    // It must not look like a time limit or a cancellation of the request either.
    [Theory(Timeout = LimitMs)]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(OperationCanceledException))]
    public async Task An_exception_only_affects_its_own_request(Type type)
    {
        var token = TestContext.Current.CancellationToken;
        var error = (Exception)Activator.CreateInstance(type)!;
        var failed = queue.RunAsync(NewRequest(1), () => throw error, token);
        var next = queue.RunAsync(NewRequest(2), Log("next", 2), token);

        queue.RunNext();
        Assert.Same(error, await Assert.ThrowsAsync(type, () => failed));

        queue.RunNext();
        Assert.Equal(2, (await next).Id);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_step_that_makes_autocad_idle_does_not_start_another_one()
    {
        var token = TestContext.Current.CancellationToken;
        var first = queue.RunAsync(
            NewRequest(1),
            () =>
            {
                ran.Add("start");

                // Only once: otherwise, a bug here would crash all the tests.
                if (ran.Count == 1)
                {
                    queue.RunNext();
                }

                ran.Add("end");
                return NewResponse(1);
            },
            token);
        var second = queue.RunAsync(NewRequest(2), Log("second", 2), token);

        queue.RunNext();
        Assert.Equal(["start", "end"], ran);
        Assert.Equal(1, (await first).Id);

        queue.RunNext();
        Assert.Equal(["start", "end", "second"], ran);
        Assert.Equal(2, (await second).Id);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_code_waiting_for_an_answer_does_not_run_on_the_main_thread()
    {
        var token = TestContext.Current.CancellationToken;
        using var release = new ManualResetEventSlim();
        var answer = queue.RunAsync(NewRequest(1), Log("request", 1), token);
        var waiting = answer.ContinueWith(
            _ => release.Wait(token), token, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        // If it ran here, this call would never end.
        var mainThread = Task.Factory.StartNew(
            queue.RunNext, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await mainThread;

        release.Set();
        await waiting;
    }

    // If it did both, the client could send it again, and change the drawing twice. Each round
    // cancels a request just as it starts, with a slightly different timing.
    [Fact(Timeout = LimitMs)]
    public async Task A_request_never_both_runs_and_gives_up()
    {
        const int Rounds = 20_000;
        var token = TestContext.Current.CancellationToken;
        using var together = new Barrier(2);
        var raceQueue = new RequestQueue(() => true, () => { });
        var runs = 0;
        var both = 0;
        var gaveUp = 0;

        var mainThread = Task.Factory.StartNew(
            () =>
            {
                for (var round = 0; round < Rounds; round++)
                {
                    together.SignalAndWait(token);
                    Thread.SpinWait(round % 40);
                    raceQueue.RunNext();
                    together.SignalAndWait(token);
                }
            },
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        var clients = Task.Factory.StartNew(
            () =>
            {
                for (var round = 0; round < Rounds; round++)
                {
                    using var cancel = new CancellationTokenSource();
                    var ranBefore = runs;
                    var answer = raceQueue.RunAsync(
                        NewRequest(round),
                        () =>
                        {
                            runs++;
                            return NewResponse(round);
                        },
                        cancel.Token);
                    together.SignalAndWait(token);
                    cancel.Cancel();
                    together.SignalAndWait(token);

                    // The main thread has finished this round, so "runs" can be read here.
                    ((Task)answer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
                    if (answer.IsCanceled)
                    {
                        gaveUp++;
                        both += runs - ranBefore;
                    }
                }
            },
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        await Task.WhenAll(mainThread, clients);

        Assert.Equal(0, both);

        // Both outcomes happened, so the two threads really did compete.
        Assert.InRange(gaveUp, 1, Rounds - 1);
    }

    // Time limits, cancellations and the main thread race to take each request.
    [Fact(Timeout = LimitMs)]
    public async Task Each_request_either_runs_once_or_never()
    {
        const int Count = 2000;
        var token = TestContext.Current.CancellationToken;
        using var signal = new SemaphoreSlim(0);
        var stop = false;
        var runs = new int[Count];
        var threads = new ConcurrentDictionary<int, bool>();
        var raceQueue = new RequestQueue(() => true, () => signal.Release());
        var mainThread = Task.Factory.StartNew(
            () =>
            {
                while (true)
                {
                    signal.Wait(token);
                    if (Volatile.Read(ref stop))
                    {
                        return;
                    }

                    raceQueue.RunNext();
                }
            },
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, Count).Select(i => Task.Run(() => SendAsync(i), token)));

        Volatile.Write(ref stop, true);
        signal.Release();
        await mainThread;
        for (var i = 0; i < Count; i++)
        {
            Assert.Equal(outcomes[i] ? 1 : 0, runs[i]);
        }

        Assert.Single(threads);

        async Task<bool> SendAsync(int i)
        {
            using var cancel = new CancellationTokenSource();
            if (i % 3 == 0)
            {
                cancel.CancelAfter(TimeSpan.FromMilliseconds(i % 7));
            }

            try
            {
                var answer = await raceQueue.RunAsync(
                    NewRequest(i, timeoutMs: i % 3 == 1 ? 1 + (i % 7) : NeverMs),
                    () =>
                    {
                        threads[Environment.CurrentManagedThreadId] = true;
                        Interlocked.Increment(ref runs[i]);
                        Thread.SpinWait(2000);
                        return NewResponse(i);
                    },
                    cancel.Token);
                Assert.Equal(i, answer.Id);
                return answer.Error is null;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    private static Request NewRequest(long id, int timeoutMs = NeverMs) =>
        new() { Id = id, Method = "test", Params = JsonSerializer.SerializeToElement(0), TimeoutMs = timeoutMs };

    private static Response NewResponse(long id) => new() { Id = id };

    private Func<Response?> Log(string name, long id) => () =>
    {
        ran.Add(name);
        return NewResponse(id);
    };
}
