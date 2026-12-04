using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Logic;

/// <summary>Runs the requests on AutoCAD's main thread, in order and one at a time.</summary>
/// <param name="isReady">
/// Called on the main thread. False if a command or a dialog is open: the requests then wait.
/// </param>
/// <param name="wake">
/// Called on any thread. Makes AutoCAD call <see cref="RunNext"/> soon, but only after it has
/// handled the user's input.
/// </param>
internal sealed class RequestQueue(Func<bool> isReady, Action wake)
{
    private readonly ConcurrentQueue<Item> waiting = new();

    // Only used on the main thread.
    private (Func<Response?> Step, TaskCompletionSource<Response> Result)? current;
    private bool running;

    /// <summary>
    /// The requests that wait or run, without those that gave up. Call it on the main thread.
    /// </summary>
    public int Count => (current is null ? 0 : 1) + waiting.Count(item => item.IsWaiting);

    /// <summary>
    /// Waits for the request's turn, then for its response. Never call it on the main thread.
    /// If the request hasn't started when its time limit is reached, the response is
    /// <see cref="ErrorCode.Busy"/>. Once it has started, only <paramref name="step"/> can end it.
    /// </summary>
    /// <param name="request">The request to run.</param>
    /// <param name="step">
    /// Runs on the main thread. If it returns null, it is called again later, after AutoCAD has
    /// handled the user's input, and only when AutoCAD is ready. No other request runs in between.
    /// </param>
    /// <param name="cancellationToken">If the request hasn't started, it never will.</param>
    /// <exception cref="OperationCanceledException">It was cancelled before it started.</exception>
    public async Task<Response> RunAsync(Request request, Func<Response?> step, CancellationToken cancellationToken)
    {
        var item = new Item(step);
        waiting.Enqueue(item);
        wake();

        // This needs its own time limit: nothing calls RunNext while a dialog is open.
        // The rest doesn't use AutoCAD, so it can run on any thread.
        Task result = item.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(request.TimeoutMs), cancellationToken);
        await result.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (item.TakeStep() is null)
        {
            return await item.Result.Task;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Response.Failure(
            request.Id,
            ErrorCode.Busy,
            "AutoCAD is busy: a command or a dialog is open, or another request is running. This request did not run.");
    }

    /// <summary>
    /// Runs one step, if there is one and AutoCAD is ready. Call it on the main thread, each time
    /// AutoCAD is idle.
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification = "RunAsync throws it instead. The next requests must still run.")]
    public void RunNext()
    {
        // A step can make AutoCAD handle messages, so this can be called while one is running.
        // It is also called many times per second during a command, so it must be fast.
        if (running || (current is null && waiting.IsEmpty) || !isReady())
        {
            return;
        }

        while (current is null && waiting.TryDequeue(out var item))
        {
            if (item.TakeStep() is { } step)
            {
                current = (step, item.Result);
            }
        }

        if (current is not { } request)
        {
            return;
        }

        running = true;
        try
        {
            if (request.Step() is { } response)
            {
                current = null;
                request.Result.SetResult(response);
            }
        }
        catch (Exception e)
        {
            current = null;
            request.Result.SetException(e);
        }
        finally
        {
            running = false;
        }

        // If AutoCAD isn't ready, it becomes idle by itself when the command or dialog closes.
        if (current is not null || !waiting.IsEmpty)
        {
            wake();
        }
    }

    private sealed class Item(Func<Response?> step)
    {
        private Func<Response?>? untaken = step;

        // Without this option, the code that waits for the response would run on the main thread.
        public TaskCompletionSource<Response> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsWaiting => Volatile.Read(ref untaken) is not null;

        /// <summary>
        /// Only the first call gets the step: either RunNext, to run it, or RunAsync, to give up.
        /// This also frees an abandoned request's memory, even if the item is still in the queue.
        /// </summary>
        public Func<Response?>? TakeStep() => Interlocked.Exchange(ref untaken, null);
    }
}
