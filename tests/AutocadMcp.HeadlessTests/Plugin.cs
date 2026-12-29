using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Autodesk.AutoCAD.ApplicationServices;
using AutocadMcp.Plugin;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using Application = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace AutocadMcp.HeadlessTests;

/// <summary>
/// The plugin's real dispatcher and handlers, without the pipe. Requests are sent from another
/// thread, like the pipe host does, and run on AutoCAD's main thread, like the Idle event does.
/// </summary>
internal sealed class Plugin
{
    // Longer than any test: a test that waits for it has failed anyway.
    private const int TimeoutMs = 10 * 60 * 1000;

    // The queue is always ready: these commands run outside any other command.
    private readonly RequestQueue queue = new(static () => true, static () => { });
    private readonly Dispatcher<Document> dispatcher;
    private readonly ConcurrentQueue<string> log = new();
    private long lastId;

    public Plugin()
    {
        dispatcher = EntryPoint.NewDispatcher(
            queue,
            (string)Application.GetSystemVariable("ACADVER"),
            (string)Application.GetSystemVariable("LOCALE"),
            log.Enqueue);
        Drawing = Application.DocumentManager.MdiActiveDocument;
        var list = Ask(DrawingList.Method, new NoParams(), ProtocolJsonContext.Default.NoParams, ProtocolJsonContext.Default.DrawingList, withDrawing: false);
        DrawingId = list.Drawings.Single(drawing => drawing.Active).Id;
    }

    /// <summary>The drawing that Core Console opened, which the requests name.</summary>
    public Document Drawing { get; }

    public string DrawingId { get; }

    public IReadOnlyList<string> Methods => dispatcher.Methods;

    /// <summary>What the handlers logged: their errors' stack traces.</summary>
    public IReadOnlyList<string> Log => [.. log];

    public Response Send<TParams>(string method, TParams parameters, JsonTypeInfo<TParams> type, bool withDrawing = true)
    {
        var request = new Request
        {
            Id = ++lastId,
            Method = method,
            Params = JsonSerializer.SerializeToElement(parameters, type),
            DrawingId = withDrawing ? DrawingId : null,
            TimeoutMs = TimeoutMs,
        };
        var answer = Task.Run(() => dispatcher.RunAsync(request, new NoProgress(), CancellationToken.None));
        while (!answer.IsCompleted)
        {
            queue.RunNext();
            Thread.Sleep(1);
        }

        return answer.GetAwaiter().GetResult();
    }

    /// <summary>The request's result. It must not fail.</summary>
    public TResult Ask<TParams, TResult>(
        string method, TParams parameters, JsonTypeInfo<TParams> type, JsonTypeInfo<TResult> resultType, bool withDrawing = true)
    {
        var response = Send(method, parameters, type, withDrawing);
        return response.Error is { } error
            ? throw new TestFailure($"{method} failed: {error.Code}: {error.Message}")
            : response.Result!.Value.Deserialize(resultType)!;
    }

    /// <summary>A batch request's result. It must not fail as a whole.</summary>
    public BatchResult Batch<TParams>(string method, TParams parameters, JsonTypeInfo<TParams> type) =>
        Ask(method, parameters, type, ProtocolJsonContext.Default.BatchResult);

    /// <summary>The request's error. It must fail.</summary>
    public ProtocolError Refused<TParams>(string method, TParams parameters, JsonTypeInfo<TParams> type, bool withDrawing = true) =>
        Send(method, parameters, type, withDrawing).Error ?? throw new TestFailure($"{method} should have failed.");

    private sealed class NoProgress : IProgress<Progress>
    {
        public void Report(Progress value)
        {
        }
    }
}
