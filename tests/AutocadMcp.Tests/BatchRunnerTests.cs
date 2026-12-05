using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using Xunit;
using Drawing = AutocadMcp.Tests.DispatcherTests.Drawing;

namespace AutocadMcp.Tests;

// PLG-04. Through the dispatcher, like the real batch methods. The tests play the main thread
// themselves, by calling RunNext: each call is one step, so one slice.
public sealed class BatchRunnerTests
{
    private const int LimitMs = 30_000;

    private readonly RequestQueue queue;
    private readonly Dispatcher<Drawing> dispatcher;
    private readonly LogFileTests.Clock clock = new();
    private readonly List<string> events = [];
    private readonly List<string> log = [];
    private readonly List<int> saved = [];
    private readonly List<(int Done, int Total)> progress = [];
    private Drawing? active = new("A");

    // What each item does, and whether a commit fails. By default, items take no time and work.
    private Func<int, ItemOutcome> work = _ => ItemOutcome.Done;
    private Func<Transaction, bool> commitFails = _ => false;
    private Func<Drawing, Transaction> begin;

    public BatchRunnerTests()
    {
        queue = new RequestQueue(() => true, () => { });
        dispatcher = new Dispatcher<Drawing>(
            queue,
            () => active,
            () => [],
            drawing =>
            {
                events.Add($"lock {drawing.Name}");
                return new Unlock(() => events.Add($"unlock {drawing.Name}"));
            },
            drawing => drawing.Name,
            log.Add);
        begin = drawing =>
        {
            events.Add($"begin {drawing.Name}");
            return new Transaction(events);
        };
        dispatcher.Add(
            "batch",
            changesDrawing: true,
            BatchRunnerTestsJsonContext.Default.BatchParams,
            parameters => BatchRunner.Start<int, Drawing, Transaction>(
                [.. Enumerable.Range(0, parameters.Count)],
                drawing => begin(drawing),
                Commit,
                (item, _, transaction) =>
                {
                    var outcome = work(item);
                    if (outcome.Error is null)
                    {
                        transaction.Items.Add(item);
                    }

                    return outcome;
                },
                clock,
                log.Add));
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_batch_runs_in_slices_of_about_1_s_each_in_one_transaction()
    {
        work = Takes(300);

        var answer = Run(10, TestContext.Current.CancellationToken);
        queue.RunNext();
        Assert.Equal(["lock A", "begin A", "commit 0 1 2 3", "unlock A"], events);
        queue.RunNext();
        Assert.False(answer.IsCompleted);
        queue.RunNext();

        Assert.Equal(
            [
                "lock A", "begin A", "commit 0 1 2 3", "unlock A",
                "lock A", "begin A", "commit 4 5 6 7", "unlock A",
                "lock A", "begin A", "commit 8 9", "unlock A",
            ],
            events);
        Assert.Equal([(4, 10), (8, 10), (10, 10)], progress);
        AssertResult(await answer, total: 10, ok: 10);
    }

    // Each step uses the request's drawing, even if the user switches to another.
    [Fact(Timeout = LimitMs)]
    public async Task A_failed_slice_is_undone_then_its_items_are_done_one_by_one_in_the_first_drawing()
    {
        work = item => item == 5 ? throw new InvalidOperationException("Bad item.") : ItemOutcome.Done;

        var answer = Run(10, TestContext.Current.CancellationToken);
        queue.RunNext();
        active = new Drawing("B");
        queue.RunNext();
        queue.RunNext();

        Assert.Equal(
            [
                "lock A", "begin A", "undo", "unlock A",
                "lock A",
                "begin A", "commit 0", "begin A", "commit 1", "begin A", "commit 2",
                "begin A", "commit 3", "begin A", "commit 4", "begin A", "undo",
                "unlock A",
                "lock A", "begin A", "commit 6 7 8 9", "unlock A",
            ],
            events);
        Assert.Equal([0, 1, 2, 3, 4, 6, 7, 8, 9], saved);
        AssertResult(
            await answer,
            total: 10,
            ok: 9,
            failed: [new() { Index = 5, Code = ErrorCode.HandlerFailed, Message = "InvalidOperationException: Bad item." }]);

        // The stack trace of the failed slice, without its message.
        var line = Assert.Single(log);
        Assert.StartsWith(
            "Request 7: items 0 to 5 failed together, so they are done again one by one: System.InvalidOperationException",
            line,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Bad item.", line, StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_failed_commit_finds_the_item_that_breaks_it()
    {
        commitFails = transaction => transaction.Items.Contains(7);

        var answer = Run(10, TestContext.Current.CancellationToken);
        queue.RunNext();
        queue.RunNext();

        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 8, 9], saved);
        AssertResult(
            await answer,
            total: 10,
            ok: 9,
            failed: [new() { Index = 7, Code = ErrorCode.HandlerFailed, Message = "InvalidOperationException: Commit failed." }]);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_expected_error_fails_its_item_only_without_undoing_the_slice()
    {
        work = item => item == 2 ? ItemOutcome.Failed(ErrorCode.NotFound, "No entity has the handle 2A.") : ItemOutcome.Done;

        var answer = Run(5, TestContext.Current.CancellationToken);
        queue.RunNext();

        Assert.Equal(["lock A", "begin A", "commit 0 1 3 4", "unlock A"], events);
        AssertResult(
            await answer,
            total: 5,
            ok: 4,
            failed: [new() { Index = 2, Code = ErrorCode.NotFound, Message = "No entity has the handle 2A." }]);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_result_lists_the_created_objects_with_their_items()
    {
        work = item => item % 2 == 0 ? ItemOutcome.Created($"{item + 10:X}") : ItemOutcome.Done;

        var answer = Run(4, TestContext.Current.CancellationToken);
        queue.RunNext();

        AssertResult(
            await answer,
            total: 4,
            ok: 4,
            created: [new() { Index = 0, Handle = "A" }, new() { Index = 2, Handle = "C" }]);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_cancelled_batch_keeps_its_finished_slices_and_says_how_far_it_got()
    {
        work = Takes(300);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var answer = Run(10, cancel.Token);
        queue.RunNext();
        await cancel.CancelAsync();
        queue.RunNext();

        Assert.Equal(["lock A", "begin A", "commit 0 1 2 3", "unlock A", "lock A", "unlock A"], events);
        var error = (await answer).Error;
        Assert.Equal(ErrorCode.Cancelled, error?.Code);
        Assert.Equal(
            "The request was cancelled after 4 of 10 items. The changes of the finished items stay in the drawing.",
            error?.Message);
        var details = error!.Details!.Value.Deserialize(ProtocolJsonContext.Default.BatchResult)!;
        Assert.Equal((10, 4, 6), (details.Total, details.Ok, details.Skipped));
    }

    [Fact(Timeout = LimitMs)]
    public async Task If_the_drawing_is_closed_between_slices_no_other_slice_runs()
    {
        work = Takes(600);

        var answer = Run(4, TestContext.Current.CancellationToken);
        queue.RunNext();
        dispatcher.DrawingClosing(new Drawing("A"));
        queue.RunNext();

        Assert.Equal(["lock A", "begin A", "commit 0 1", "unlock A"], events);
        Assert.Equal(ErrorCode.HandlerFailed, (await answer).Error?.Code);
        Assert.Equal(
            "The drawing was closed before the request finished. Earlier steps may already have changed it.",
            (await answer).Error?.Message);
    }

    // In French, numbers would become 1,5 in AutoCAD's own number format.
    [Fact(Timeout = LimitMs)]
    public async Task Numbers_have_a_point_in_every_slice_and_retry_and_the_format_is_back_between_them()
    {
        var french = CultureInfo.GetCultureInfo("fr-FR");
        CultureInfo.CurrentCulture = french;
        List<string> texts = [];
        work = item =>
        {
            texts.Add($"{1.5}");
            clock.UtcNow += TimeSpan.FromMilliseconds(600);
            return item == 2 ? throw new InvalidOperationException($"Bad size: {1.5}.") : ItemOutcome.Done;
        };

        // Slice 0-1, the failed slice 2, item 2 alone, then slice 3.
        var answer = Run(4, TestContext.Current.CancellationToken);
        for (var step = 0; step < 4; step++)
        {
            queue.RunNext();
            Assert.Same(french, CultureInfo.CurrentCulture);
        }

        Assert.Equal(["1.5", "1.5", "1.5", "1.5", "1.5"], texts);
        Assert.Equal("InvalidOperationException: Bad size: 1.5.", Assert.Single(ResultOf(await answer).Failed).Message);
    }

    // At least the first item is retried alone, so the batch still ends.
    [Fact(Timeout = LimitMs)]
    public async Task If_no_transaction_can_start_each_item_fails()
    {
        begin = _ => throw new InvalidOperationException("No transaction.");

        var answer = Run(3, TestContext.Current.CancellationToken);
        for (var step = 0; step < 6; step++)
        {
            queue.RunNext();
        }

        AssertResult(
            await answer,
            total: 3,
            ok: 0,
            failed: [.. Enumerable.Range(0, 3).Select(i => new ItemError { Index = i, Code = ErrorCode.HandlerFailed, Message = "InvalidOperationException: No transaction." })]);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_empty_batch_ends_at_once_without_a_transaction()
    {
        var answer = Run(0, TestContext.Current.CancellationToken);
        queue.RunNext();

        Assert.Equal(["lock A", "unlock A"], events);
        Assert.Equal([(0, 0)], progress);
        AssertResult(await answer, total: 0, ok: 0);
    }

    [Fact]
    public void A_batch_result_has_this_json()
    {
        var result = new BatchResult
        {
            Total = 4,
            Ok = 2,
            Skipped = 1,
            Failed = [new() { Index = 1, Code = ErrorCode.NotFound, Message = "No entity has the handle 2A." }],
            Created = [new() { Index = 0, Handle = "1F3" }],
        };
        const string Json = """{"total":4,"ok":2,"skipped":1,"failed":[{"index":1,"code":"not_found","message":"No entity has the handle 2A."}],"created":[{"index":0,"handle":"1F3"}]}""";

        Assert.Equal(Json, JsonSerializer.Serialize(result, ProtocolJsonContext.Default.BatchResult));
        Assert.Equal(
            Json,
            JsonSerializer.Serialize(JsonSerializer.Deserialize(Json, ProtocolJsonContext.Default.BatchResult)!, ProtocolJsonContext.Default.BatchResult));
    }

    private static BatchResult ResultOf(Response answer)
    {
        Assert.Null(answer.Error);
        return answer.Result!.Value.Deserialize(ProtocolJsonContext.Default.BatchResult)!;
    }

    private static void AssertResult(
        Response answer, int total, int ok, ItemError[]? failed = null, CreatedObject[]? created = null)
    {
        var result = ResultOf(answer);
        Assert.Equal(7, answer.Id);
        Assert.Equal((total, ok, 0), (result.Total, result.Ok, result.Skipped));
        Assert.Equal(failed ?? [], result.Failed);
        Assert.Equal(created ?? [], result.Created);
    }

    // Each item moves the clock by this time.
    private Func<int, ItemOutcome> Takes(int milliseconds) => _ =>
    {
        clock.UtcNow += TimeSpan.FromMilliseconds(milliseconds);
        return ItemOutcome.Done;
    };

    private Task<Response> Run(int count, CancellationToken cancellationToken) =>
        dispatcher.RunAsync(
            new Request
            {
                Id = 7,
                Method = "batch",
                Params = JsonSerializer.SerializeToElement(new BatchParams { Count = count }, BatchRunnerTestsJsonContext.Default.BatchParams),
                DrawingId = dispatcher.IdOf(new Drawing("A")),
                TimeoutMs = 600_000,
            },
            new Updates(progress),
            cancellationToken);

    private void Commit(Transaction transaction)
    {
        if (commitFails(transaction))
        {
            throw new InvalidOperationException("Commit failed.");
        }

        transaction.Committed = true;
        saved.AddRange(transaction.Items);
        events.Add($"commit {string.Join(' ', transaction.Items)}");
    }

    internal sealed record BatchParams
    {
        public required int Count { get; init; }
    }

    // Disposing it without a commit undoes it, like AutoCAD's.
    private sealed class Transaction(List<string> events) : IDisposable
    {
        public List<int> Items { get; } = [];
        public bool Committed { get; set; }

        public void Dispose()
        {
            if (!Committed)
            {
                events.Add("undo");
            }
        }
    }

    private sealed class Unlock(Action unlock) : IDisposable
    {
        public void Dispose() => unlock();
    }

    // Records each update at once, on the thread that reports it.
    private sealed class Updates(List<(int Done, int Total)> received) : IProgress<Progress>
    {
        public void Report(Progress value) => received.Add((value.Done, value.Total));
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BatchRunnerTests.BatchParams))]
internal sealed partial class BatchRunnerTestsJsonContext : JsonSerializerContext;
