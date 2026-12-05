using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Logic;

/// <summary>What one item of a batch gave (PLG-04).</summary>
internal sealed record ItemOutcome
{
    /// <summary>Done, and created nothing.</summary>
    public static ItemOutcome Done { get; } = new();

    public string? Handle { get; private init; }
    public ProtocolError? Error { get; private init; }

    /// <param name="handle">The created object's handle, in hexadecimal.</param>
    public static ItemOutcome Created(string handle) => new() { Handle = handle };

    /// <summary>An error that the item's work expected, like a missing layer. It must have changed nothing.</summary>
    public static ItemOutcome Failed(ErrorCode code, string message) =>
        new() { Error = new ProtocolError { Code = code, Message = message } };
}

/// <summary>
/// Runs the items of a batch request in slices of about 1 s (PLG-04), so that AutoCAD handles
/// the user's input between two slices. Each slice is one step of the request, so the
/// dispatcher's rules apply to each one: number format, drawing lock and the request's drawing.
/// </summary>
internal static class BatchRunner
{
    /// <summary>A slice ends after the item that reaches this time.</summary>
    public static readonly TimeSpan SliceTime = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Makes the steps of one request, for the <see cref="Dispatcher{TDrawing}"/>'s Add with a
    /// start. Each slice is one transaction. If it throws, it is undone, then its items are done
    /// again one per transaction, in later steps, so that one bad item never fails the others.
    /// Between steps, it reports progress and stops if the request was cancelled: the finished
    /// items stay done, and the answer is <see cref="ErrorCode.Cancelled"/> with the
    /// <see cref="BatchResult"/> in its details.
    /// </summary>
    /// <param name="items">The request's items.</param>
    /// <param name="begin">Starts a transaction in the drawing. Disposing it without a commit undoes its changes.</param>
    /// <param name="commit">Keeps the transaction's changes.</param>
    /// <param name="process">
    /// Does one item in the transaction. It returns the errors that it expects, after changing
    /// nothing, and throws for the others.
    /// </param>
    /// <param name="time">Measures the slices.</param>
    /// <param name="log">Gets the failed slices' stack traces. Can be called by several threads at once.</param>
    public static Func<HandlerContext<TDrawing>, Response?> Start<TItem, TDrawing, TTransaction>(
        IReadOnlyList<TItem> items,
        Func<TDrawing, TTransaction> begin,
        Action<TTransaction> commit,
        Func<TItem, TDrawing, TTransaction, ItemOutcome> process,
        TimeProvider time,
        Action<string> log)
        where TTransaction : IDisposable =>
        new Run<TItem, TDrawing, TTransaction>(items, begin, commit, process, time, log).Step;

    private sealed class Run<TItem, TDrawing, TTransaction>(
        IReadOnlyList<TItem> items,
        Func<TDrawing, TTransaction> begin,
        Action<TTransaction> commit,
        Func<TItem, TDrawing, TTransaction, ItemOutcome> process,
        TimeProvider time,
        Action<string> log)
        where TTransaction : IDisposable
    {
        private readonly List<ItemError> failed = [];
        private readonly List<CreatedObject> created = [];
        private int ok;

        // The first item that isn't done. Up to retryEnd, the items are done one per transaction.
        private int next;
        private int retryEnd;

        public Response? Step(HandlerContext<TDrawing> context)
        {
            if (context.CancellationToken.IsCancellationRequested)
            {
                return new Response
                {
                    Id = context.RequestId,
                    Error = new ProtocolError
                    {
                        Code = ErrorCode.Cancelled,
                        Message = $"The request was cancelled after {next} of {items.Count} items. "
                            + "The changes of the finished items stay in the drawing.",
                        Details = JsonSerializer.SerializeToElement(Result(), ProtocolJsonContext.Default.BatchResult),
                    },
                };
            }

            var start = time.GetTimestamp();
            if (next < retryEnd)
            {
                RunAlone(context.Drawing, start);
            }
            else if (next < items.Count)
            {
                RunSlice(context, start);
            }

            context.Progress.Report(new Progress { Done = next, Total = items.Count });
            return next < items.Count
                ? null
                : new Response
                {
                    Id = context.RequestId,
                    Result = JsonSerializer.SerializeToElement(Result(), ProtocolJsonContext.Default.BatchResult),
                };
        }

        [SuppressMessage("Design", "CA1031", Justification = "One item's error must not fail the others: its items are done again one by one.")]
        private void RunSlice(HandlerContext<TDrawing> context, long start)
        {
            var outcomes = new List<ItemOutcome>();
            var end = next;
            try
            {
                using var transaction = begin(context.Drawing);
                do
                {
                    end++;
                    outcomes.Add(process(items[end - 1], context.Drawing, transaction));
                }
                while (end < items.Count && time.GetElapsedTime(start) < SliceTime);

                commit(transaction);
            }
            catch (Exception e)
            {
                // Disposing the transaction undid the slice. Its items, up to the one that failed,
                // are done again one per transaction, from the next step. At least the first one,
                // in case the transaction couldn't even start.
                retryEnd = Math.Max(end, next + 1);
                log($"Request {context.RequestId}: items {next} to {retryEnd - 1} failed together, "
                    + $"so they are done again one by one: {ExceptionText.ForLog(e)}");
                return;
            }

            foreach (var outcome in outcomes)
            {
                Record(next, outcome);
                next++;
            }
        }

        [SuppressMessage("Design", "CA1031", Justification = "One item's error must not fail the others. It goes into the result.")]
        private void RunAlone(TDrawing drawing, long start)
        {
            do
            {
                ItemOutcome outcome;
                try
                {
                    using var transaction = begin(drawing);
                    outcome = process(items[next], drawing, transaction);
                    commit(transaction);
                }
                catch (Exception e)
                {
                    outcome = ItemOutcome.Failed(ErrorCode.HandlerFailed, $"{e.GetType().Name}: {e.Message}");
                }

                Record(next, outcome);
                next++;
            }
            while (next < retryEnd && time.GetElapsedTime(start) < SliceTime);
        }

        private void Record(int index, ItemOutcome outcome)
        {
            if (outcome.Error is { } error)
            {
                failed.Add(new ItemError { Index = index, Code = error.Code, Message = error.Message });
                return;
            }

            ok++;
            if (outcome.Handle is { } handle)
            {
                created.Add(new CreatedObject { Index = index, Handle = handle });
            }
        }

        private BatchResult Result() => new()
        {
            Total = items.Count,
            Ok = ok,
            Skipped = items.Count - next,
            Failed = failed,
            Created = created,
        };
    }
}
