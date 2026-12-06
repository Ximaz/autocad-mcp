using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

// The tests play the main thread themselves, by calling RunNext.
public sealed class DispatcherTests
{
    private const int LimitMs = 30_000;

    private readonly RequestQueue queue;
    private readonly Dispatcher<Drawing> dispatcher;
    private readonly List<string> events = [];
    private readonly List<string> log = [];
    private readonly List<Drawing> open = [new("A"), new("B")];
    private Drawing? active = new("A");
    private bool ready = true;

    public DispatcherTests()
    {
        queue = new RequestQueue(() => ready, () => { });
        dispatcher = new Dispatcher<Drawing>(
            queue,
            () => active,
            () => open,
            drawing =>
            {
                events.Add($"lock {drawing.Name}");
                return new Unlock(() => events.Add($"unlock {drawing.Name}"));
            },
            drawing => drawing.Name,
            log.Add);
    }

    [Fact]
    public void Methods_are_the_names_of_the_handlers_and_list_drawings()
    {
        Assert.Equal([DrawingList.Method], dispatcher.Methods);

        Add("first", (_, context) => Done(context));
        Add("second", (_, context) => Done(context));

        Assert.Equal(["first", "second", DrawingList.Method], dispatcher.Methods);
        Assert.Throws<ArgumentException>(() => Add("first", (_, context) => Done(context)));
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_method_without_a_drawing_runs_once_without_a_lock_and_names_the_drawing_it_gives()
    {
        var token = TestContext.Current.CancellationToken;
        var runs = new List<(string Name, long RequestId)>();
        dispatcher.AddWithoutDrawing("open", DispatcherTestsJsonContext.Default.TestParams, (parameters, requestId) =>
        {
            runs.Add((parameters.Name, requestId));
            return new Response { Id = requestId, Drawing = "C" };
        });

        var answer = RunAsync(NewRequest("open", """{"name":"x"}""") with { DrawingId = null }, token);
        queue.RunNext();
        var refused = await RunAsync(NewRequest("open", "null") with { DrawingId = null }, token);

        Assert.Equal(["open", DrawingList.Method], dispatcher.Methods);
        Assert.Equal([("x", 7L)], runs);
        Assert.Equal((7L, "C", null), ((await answer).Id, (await answer).Drawing, (await answer).Error));
        Assert.Equal((ErrorCode.InvalidArguments, "Invalid params: params must not be null."), (refused.Error?.Code, refused.Error?.Message));
        Assert.Empty(events);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_unknown_method_is_refused_even_if_autocad_is_busy()
    {
        ready = false;
        Add("test", (_, context) => Done(context));

        var answer = await RunAsync(NewRequest("Test"), TestContext.Current.CancellationToken);

        Assert.Equal(7, answer.Id);
        Assert.Equal(ErrorCode.UnknownMethod, answer.Error?.Code);
        Assert.Equal("Unknown method: Test", answer.Error?.Message);
        Assert.Null(answer.Drawing);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_handler_gets_its_params_and_context_on_the_main_thread()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var progress = new NoProgress();
        TestParams? parameters = null;
        HandlerContext<Drawing>? context = null;
        var thread = 0;
        Add("test", (p, c) =>
        {
            (parameters, context, thread) = (p, c, Environment.CurrentManagedThreadId);
            return new Response { Id = c.RequestId, Result = JsonSerializer.SerializeToElement(p.Size * 2) };
        });

        // The request's drawing, not the active one.
        var answer = dispatcher.RunAsync(NewRequest("test", """{"name":"a","size":1.5}""", "B"), progress, cancel.Token);
        Assert.Null(parameters);
        queue.RunNext();

        Assert.Equal(Environment.CurrentManagedThreadId, thread);
        Assert.Equal(("a", 1.5), (parameters?.Name, parameters?.Size));
        Assert.Equal(7, context?.RequestId);
        Assert.Equal(new Drawing("B"), context?.Drawing);
        Assert.Equal(cancel.Token, context?.CancellationToken);
        Assert.Same(progress, context?.Progress);
        Assert.Equal((3, "B"), ((await answer).Result?.GetDouble(), (await answer).Drawing));
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("null", "params")]
    [InlineData("[]", "$")]
    [InlineData("""{"size":1}""", "name")]
    [InlineData("""{"name":null}""", "name")]
    [InlineData("""{"name":"a","size":"big"}""", "$.size")]
    [InlineData("""{"name":"a","items":[{"radius":1},{"radius":true}]}""", "$.items[1].radius")]
    [InlineData("""{"name":"a","items":[{"radius":1},{"radius":-2.5}]}""", "radius must be greater than 0 (got -2.5). Path: $.items[1]")]
    [InlineData("""{"name":"a","items":[{"radius":1e400}]}""", "radius must be finite. Path: $.items[0]")]
    [InlineData("""{"name":"a","shape":{}}""", "$.shape")]
    [InlineData("""{"name":"a","shape":{"type":"unknown"}}""", "$.shape")]
    public async Task Invalid_params_are_refused_with_the_field_even_if_autocad_is_busy(string json, string expected)
    {
        ready = false;
        UseFrench();
        Add("test", (_, context) => Done(context));

        var answer = await RunAsync(NewRequest("test", json), TestContext.Current.CancellationToken);

        Assert.Equal(7, answer.Id);
        Assert.Equal(ErrorCode.InvalidArguments, answer.Error?.Code);
        Assert.StartsWith("Invalid params: ", answer.Error?.Message, StringComparison.Ordinal);
        Assert.Contains(expected, answer.Error?.Message, StringComparison.Ordinal);

        // .NET's own messages already have the path: it isn't added twice.
        Assert.True(answer.Error!.Message.Split("Path:").Length <= 2, answer.Error.Message);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Without_a_drawing_or_with_a_closed_one_the_handler_does_not_run()
    {
        Add("test", changesDrawing: true, (_, context) => Done(context));
        var without = NewRequest("test") with { DrawingId = null };
        var closed = NewRequest("test");
        dispatcher.DrawingClosing(new Drawing("A"));

        // Refused at once, even if AutoCAD is busy.
        ready = false;
        var refused = await RunAsync(without, TestContext.Current.CancellationToken);
        ready = true;
        var answer = RunAsync(closed, TestContext.Current.CancellationToken);
        queue.RunNext();

        Assert.Equal((ErrorCode.InvalidArguments, "test needs the ID of a drawing."), (refused.Error?.Code, refused.Error?.Message));
        Assert.Equal(
            (ErrorCode.DrawingClosed, "The request's drawing isn't open in AutoCAD."),
            ((await answer).Error?.Code, (await answer).Error?.Message));
        Assert.Empty(events);
    }

    [Fact(Timeout = LimitMs)]
    public async Task list_drawings_gives_each_open_drawing_an_ID_that_is_never_used_again()
    {
        var token = TestContext.Current.CancellationToken;
        active = new Drawing("B");

        var first = await ListAsync(token);
        var again = await ListAsync(token);
        dispatcher.DrawingClosing(new Drawing("A"));
        var reopened = await ListAsync(token);
        open.Clear();
        var none = await ListAsync(token);

        Assert.Equal([("A", false), ("B", true)], first.Select(drawing => (drawing.Name, drawing.Active)));
        Assert.All(first, drawing => Assert.Matches("^[0-9a-f]{32}$", drawing.Id));
        Assert.NotEqual(first[0].Id, first[1].Id);
        Assert.Equal(first, again);

        // A new drawing can get a closed one's address in AutoCAD, and so be equal to it.
        Assert.NotEqual(first[0].Id, reopened[0].Id);
        Assert.Equal(first[1], reopened[1]);
        Assert.Empty(none);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_exception_fails_its_request_only_and_its_stack_trace_is_only_logged()
    {
        // A JsonException from a handler doesn't mean that the params are invalid.
        Add("fails", (_, _) => throw new JsonException("Oops."));
        Add("works", (_, context) => Done(context));

        var failed = RunAsync(NewRequest("fails"), TestContext.Current.CancellationToken);
        var worked = RunAsync(NewRequest("works"), TestContext.Current.CancellationToken);
        queue.RunNext();
        queue.RunNext();

        Assert.Equal(7, (await failed).Id);
        Assert.Equal(ErrorCode.HandlerFailed, (await failed).Error?.Code);
        Assert.Equal("JsonException: Oops.", (await failed).Error?.Message);
        Assert.Contains(nameof(DispatcherTests), Assert.Single(log), StringComparison.Ordinal);
        Assert.Contains("(fails)", log[0], StringComparison.Ordinal);
        Assert.Null((await worked).Error);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_answer_has_the_message_of_a_failed_handler_but_the_log_does_not()
    {
        Add("fails", (_, _) => ExceptionTextTests.Throw<Response?>());

        var answer = RunAsync(NewRequest("fails"), TestContext.Current.CancellationToken);
        queue.RunNext();

        Assert.Equal("InvalidOperationException: SECRET", (await answer).Error?.Message);
        Assert.StartsWith("Request 7 (fails) failed: ", Assert.Single(log), StringComparison.Ordinal);
        ExceptionTextTests.AssertLogged(log[0]);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_exception_while_the_params_are_read_is_a_failure()
    {
        Add("test", (_, context) => Done(context));

        var answer = await RunAsync(NewRequest("test", """{"name":"throw"}"""), TestContext.Current.CancellationToken);

        Assert.Equal(ErrorCode.HandlerFailed, answer.Error?.Code);
        Assert.Equal("InvalidOperationException: SECRET", answer.Error?.Message);
        ExceptionTextTests.AssertLogged(Assert.Single(log));
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_is_only_a_cancellation_if_the_request_was_cancelled(bool cancelled)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var steps = 0;
        Add("test", changesDrawing: true, (_, _) => ++steps == 1 ? null : throw new OperationCanceledException("Stopped."));

        var answer = RunAsync(NewRequest("test"), cancel.Token);
        queue.RunNext();
        if (cancelled)
        {
            await cancel.CancelAsync();
        }

        queue.RunNext();

        // The host answers "cancelled".
        if (cancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer);
            Assert.Empty(log);
        }
        else
        {
            Assert.Equal(ErrorCode.HandlerFailed, (await answer).Error?.Code);
        }

        Assert.Equal(["lock A", "unlock A", "lock A", "unlock A"], events);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Numbers_become_text_with_a_point_in_every_step()
    {
        UseFrench();
        var french = CultureInfo.CurrentCulture;
        var language = CultureInfo.CurrentUICulture;
        Assert.All(NumbersAsText(1.5), text => Assert.Equal("1,5", text));
        List<string> texts = [];
        var steps = 0;
        Add("test", (_, context) =>
        {
            Assert.Same(language, CultureInfo.CurrentUICulture);
            texts.AddRange(NumbersAsText(1.5));
            return ++steps < 3 ? null : Done(context);
        });

        var answer = RunAsync(NewRequest("test"), TestContext.Current.CancellationToken);
        Assert.Same(french, CultureInfo.CurrentCulture);
        for (var step = 1; step <= 3; step++)
        {
            queue.RunNext();

            Assert.Equal(5 * step, texts.Count);
            Assert.Same(french, CultureInfo.CurrentCulture);
        }

        Assert.All(texts, text => Assert.Equal("1.5", text));
        Assert.Null((await answer).Error);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Numbers_have_a_point_in_the_error_and_the_format_is_restored_after_it()
    {
        UseFrench();
        var french = CultureInfo.CurrentCulture;

        // Its message is only made when it is read.
        var error = new ArgumentOutOfRangeException(null, 1.5, "Too small.");
        Assert.Contains("1,5", error.Message, StringComparison.Ordinal);
        Add("test", (_, _) => throw error);

        var answer = RunAsync(NewRequest("test"), TestContext.Current.CancellationToken);
        queue.RunNext();

        Assert.Same(french, CultureInfo.CurrentCulture);
        Assert.StartsWith(
            "ArgumentOutOfRangeException: Too small.", (await answer).Error?.Message, StringComparison.Ordinal);
        Assert.Contains("1.5", (await answer).Error?.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_drawing_is_locked_during_each_step_but_not_between_them()
    {
        var steps = 0;
        Add("test", changesDrawing: true, (_, context) =>
        {
            events.Add($"step {++steps}");
            return steps switch
            {
                1 => null,
                2 => Done(context),
                _ => throw new InvalidOperationException("Oops."),
            };
        });

        var answer = RunAsync(NewRequest("test"), TestContext.Current.CancellationToken);
        Assert.Empty(events);
        queue.RunNext();
        Assert.Equal(["lock A", "step 1", "unlock A"], events);
        queue.RunNext();
        Assert.Equal(["lock A", "step 1", "unlock A", "lock A", "step 2", "unlock A"], events);
        Assert.Null((await answer).Error);

        events.Clear();
        answer = RunAsync(NewRequest("test"), TestContext.Current.CancellationToken);
        queue.RunNext();
        Assert.Equal(["lock A", "step 3", "unlock A"], events);
        Assert.Equal(ErrorCode.HandlerFailed, (await answer).Error?.Code);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_handler_that_only_reads_never_locks_the_drawing()
    {
        Add("test", (_, context) => Done(context));

        var answer = RunAsync(NewRequest("test"), TestContext.Current.CancellationToken);
        queue.RunNext();

        Assert.Null((await answer).Error);
        Assert.Empty(events);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_request_runs_in_its_drawing_whichever_is_active()
    {
        AddSteps(3, changesDrawing: true);
        var answer = RunAsync(NewRequest("test", drawing: "B"), TestContext.Current.CancellationToken);
        queue.RunNext();

        active = new Drawing("C");
        queue.RunNext();
        active = null;
        dispatcher.DrawingClosing(new Drawing("A"));
        queue.RunNext();

        Assert.Null((await answer).Error);
        Assert.Equal("B", (await answer).Drawing);
        Assert.Equal(
            ["lock B", "step in B", "unlock B", "lock B", "step in B", "unlock B", "lock B", "step in B", "unlock B"],
            events);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(true, "The drawing was closed before the request finished. Earlier steps may already have changed it.")]
    [InlineData(false, "The drawing was closed before the request finished.")]
    public async Task If_the_drawing_is_closed_the_request_stops(bool changesDrawing, string expected)
    {
        AddSteps(2, changesDrawing);
        var request = NewRequest("test");
        var answer = RunAsync(request, TestContext.Current.CancellationToken);
        queue.RunNext();

        // Another object for the same drawing. The new one has the same name, like a new drawing
        // that gets the old one's address in AutoCAD: it must not be mistaken for it.
        dispatcher.DrawingClosing(new Drawing("A"));
        var reopened = NewRequest("test");
        events.Clear();
        queue.RunNext();

        Assert.Empty(events);
        Assert.Equal(7, (await answer).Id);
        Assert.Equal(ErrorCode.HandlerFailed, (await answer).Error?.Code);
        Assert.Equal(expected, (await answer).Error?.Message);
        Assert.NotEqual(request.DrawingId, reopened.DrawingId);

        // A request for the new drawing works.
        answer = RunAsync(reopened, TestContext.Current.CancellationToken);
        queue.RunNext();
        queue.RunNext();

        Assert.Null((await answer).Error);
        Assert.Equal(2, events.Count(e => e == "step in A"));
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_drawing_can_be_closed_when_no_request_runs()
    {
        dispatcher.DrawingClosing(new Drawing("A"));
        AddSteps(1, changesDrawing: false);
        for (var i = 0; i < 2; i++)
        {
            var answer = RunAsync(NewRequest("test"), TestContext.Current.CancellationToken);
            queue.RunNext();
            dispatcher.DrawingClosing(new Drawing("A"));

            Assert.Null((await answer).Error);
        }
    }

    private static void UseFrench() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");

    // The forms that the culture rules miss (FND-02).
    private static string[] NumbersAsText(double number) =>
    [
        $"{number}",
        "" + number,
        string.Concat(number, ""),
        string.Join(";", number, "").TrimEnd(';'),
        new StringBuilder().Append(number).ToString(),
    ];

    private static Response Done(HandlerContext<Drawing> context) => new() { Id = context.RequestId };

    private Request NewRequest(string method, string json = """{"name":"a"}""", string drawing = "A") => new()
    {
        Id = 7,
        Method = method,
        Params = JsonSerializer.Deserialize<JsonElement>(json),
        DrawingId = dispatcher.IdOf(new Drawing(drawing)),
        TimeoutMs = 600_000,
    };

    private Task<Response> RunAsync(Request request, CancellationToken cancellationToken) =>
        dispatcher.RunAsync(request, new NoProgress(), cancellationToken);

    private async Task<IReadOnlyList<ListedDrawing>> ListAsync(CancellationToken cancellationToken)
    {
        var answer = RunAsync(
            new Request { Id = 8, Method = DrawingList.Method, Params = JsonSerializer.Deserialize<JsonElement>("{}"), TimeoutMs = 600_000 },
            cancellationToken);
        queue.RunNext();
        return (await answer).Result!.Value.Deserialize(ProtocolJsonContext.Default.DrawingList)!.Drawings;
    }

    private void Add(string method, Handler<TestParams, Drawing> handler) =>
        Add(method, changesDrawing: false, handler);

    private void Add(string method, bool changesDrawing, Handler<TestParams, Drawing> handler) =>
        dispatcher.Add(method, changesDrawing, DispatcherTestsJsonContext.Default.TestParams, handler);

    // Each request takes this number of steps.
    private void AddSteps(int count, bool changesDrawing)
    {
        var steps = new Dictionary<HandlerContext<Drawing>, int>(ReferenceEqualityComparer.Instance);
        Add("test", changesDrawing, (_, context) =>
        {
            events.Add($"step in {context.Drawing.Name}");
            steps[context] = steps.GetValueOrDefault(context) + 1;
            return steps[context] < count ? null : Done(context);
        });
    }

    // A record: two objects with the same name are equal, like AutoCAD's objects for one drawing.
    internal sealed record Drawing(string Name);

    internal sealed record TestParams : IJsonOnDeserialized
    {
        public required string Name { get; init; }
        public double Size { get; init; }
        public IReadOnlyList<TestItem>? Items { get; init; }
        public TestShape? Shape { get; init; }

        void IJsonOnDeserialized.OnDeserialized()
        {
            if (Name is null)
            {
                throw new JsonException("name must not be null.");
            }

            if (Name == "throw")
            {
                ExceptionTextTests.Throw<object>();
            }
        }
    }

    internal sealed record TestItem : IJsonOnDeserialized
    {
        public double Radius { get; init; }

        void IJsonOnDeserialized.OnDeserialized()
        {
            if (!double.IsFinite(Radius))
            {
                throw new JsonException("radius must be finite.");
            }

            if (Radius <= 0)
            {
                throw new JsonException($"radius must be greater than 0 (got {Radius}).");
            }
        }
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
    [JsonDerivedType(typeof(TestCircle), "circle")]
    internal abstract record TestShape;

    internal sealed record TestCircle : TestShape;

    private sealed class Unlock(Action unlock) : IDisposable
    {
        public void Dispose() => unlock();
    }

    private sealed class NoProgress : IProgress<Progress>
    {
        public void Report(Progress value)
        {
        }
    }
}

// Like ProtocolJsonContext.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DispatcherTests.TestParams))]
internal sealed partial class DispatcherTestsJsonContext : JsonSerializerContext;
