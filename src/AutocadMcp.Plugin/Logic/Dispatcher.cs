using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Logic;

/// <summary>
/// Runs one kind of request, on AutoCAD's main thread. If it returns null, it is called again
/// with the same arguments, after AutoCAD has handled the user's input.
/// </summary>
/// <remarks>
/// Never use await here: the code after it could run on another thread, which can crash AutoCAD.
/// ConfigureAwait(false) makes this more likely, so never use it in code that uses AutoCAD
/// (CA2007, which asks for it, is only on in Protocol).
/// The response must only contain finished values. A lazy sequence (yield, or LINQ without
/// ToList) or a FormattableString would become text after the handler returns, with the user's
/// number format: 1,5 instead of 1.5 in French. So make the result's JsonElement here.
/// </remarks>
/// <param name="parameters">Already checked by its type.</param>
/// <param name="context">The same object for all the steps of a request.</param>
internal delegate Response? Handler<in TParams, TDrawing>(TParams parameters, HandlerContext<TDrawing> context);

/// <summary>What a handler needs, apart from its params.</summary>
/// <param name="RequestId">The response's ID.</param>
/// <param name="Drawing">
/// The only drawing to use. Never use the active one: the user can switch between two steps.
/// </param>
/// <param name="CancellationToken">Cancelled if the client no longer wants the answer.</param>
/// <param name="Progress">Tells the client how far the request has got, without waiting.</param>
internal sealed record HandlerContext<TDrawing>(
    long RequestId, TDrawing Drawing, CancellationToken CancellationToken, IProgress<Progress> Progress);

/// <summary>
/// Finds the handler of each request and runs it through the queue. An exception becomes an
/// error response, and its stack trace only goes to the log, without its message.
/// </summary>
/// <typeparam name="TDrawing">AutoCAD's Document, or a fake one in the tests.</typeparam>
/// <param name="queue">Runs the handlers.</param>
/// <param name="getActiveDrawing">Called on the main thread. Null if no drawing is open.</param>
/// <param name="lockDrawing">Called on the main thread. Disposing the result releases the lock.</param>
/// <param name="nameOf">
/// Called on the main thread. The drawing's full path, or its name if it was never saved. Each
/// response gives it, for the server's audit log (SRV-08).
/// </param>
/// <param name="log">Can be called by several threads at once, and must never throw.</param>
internal sealed class Dispatcher<TDrawing>(
    RequestQueue queue,
    Func<TDrawing?> getActiveDrawing,
    Func<TDrawing, IDisposable> lockDrawing,
    Func<TDrawing, string> nameOf,
    Action<string> log)
    where TDrawing : class
{
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    // Only used on the main thread: the drawing of the last request that started, or null if it
    // was closed. One is enough, because no other request runs between a request's steps.
    private TDrawing? drawing;

    public IReadOnlyList<string> Methods => [.. entries.Keys];

    /// <summary>Call it before the first request.</summary>
    /// <param name="method">The name that requests use.</param>
    /// <param name="changesDrawing">If true, the drawing is locked during each step.</param>
    /// <param name="paramsType">
    /// Checks the params. It must refuse bad values with a <see cref="JsonException"/> that names
    /// the field, and never use AutoCAD. JSON numbers like 1e400 become Infinity with no error.
    /// </param>
    /// <param name="handler">Runs the requests.</param>
    public void Add<TParams>(
        string method, bool changesDrawing, JsonTypeInfo<TParams> paramsType, Handler<TParams, TDrawing> handler)
        where TParams : class =>
        Add(method, changesDrawing, paramsType, parameters => context => handler(parameters, context));

    /// <summary>
    /// Like the other Add, for requests that keep their own state between steps, like batches
    /// (PLG-04).
    /// </summary>
    /// <param name="method">The name that requests use.</param>
    /// <param name="changesDrawing">If true, the drawing is locked during each step.</param>
    /// <param name="paramsType">Like in the other Add.</param>
    /// <param name="start">
    /// Called once per request, with its params, when they are read: not on the main thread, so
    /// it must not use AutoCAD. Returns what runs each step of that request, like a
    /// <see cref="Handler{TParams, TDrawing}"/>.
    /// </param>
    public void Add<TParams>(
        string method,
        bool changesDrawing,
        JsonTypeInfo<TParams> paramsType,
        Func<TParams, Func<HandlerContext<TDrawing>, Response?>> start)
        where TParams : class =>
        entries.Add(method, new Entry(changesDrawing, json =>
            start(json.Deserialize(paramsType) ?? throw new JsonException("params must not be null."))));

    /// <summary>
    /// Call it on the main thread just before AutoCAD closes a drawing, while it can still be
    /// compared: later, a new drawing could be mistaken for it.
    /// </summary>
    public void DrawingClosing(TDrawing closing)
    {
        // Not ==, which would compare references: AutoCAD can use several objects for one drawing.
        if (closing.Equals(drawing))
        {
            drawing = null;
        }
    }

    /// <summary>Never call it on the main thread.</summary>
    /// <exception cref="OperationCanceledException">The request was cancelled.</exception>
    public Task<Response> RunAsync(
        Request request, IProgress<Progress> progress, CancellationToken cancellationToken)
    {
        if (!entries.TryGetValue(request.Method, out var entry))
        {
            return Task.FromResult(
                Response.Failure(request.Id, ErrorCode.UnknownMethod, $"Unknown method: {request.Method}"));
        }

        // Not on the main thread, so large params don't block AutoCAD. Mistakes are also
        // reported if AutoCAD is busy.
        Func<HandlerContext<TDrawing>, Response?>? run = null;
        if (Protect(request, ReadParams, cancellationToken) is { } error)
        {
            return Task.FromResult(error);
        }

        HandlerContext<TDrawing>? context = null;
        string? drawingName = null;
        return queue.RunAsync(
            request,
            () => Protect(request, RunStep, cancellationToken) is { } response ? response with { Drawing = drawingName } : null,
            cancellationToken);

        Response? ReadParams()
        {
            try
            {
                run = entry.Read(request.Params);
                return null;
            }
            catch (Exception e) when (e is JsonException or NotSupportedException)
            {
                // NotSupportedException is .NET's error when a "type" is missing.
                // .NET's messages contain the path, but not the ones from our types.
                var path = e is JsonException { Path: { } p } && !e.Message.Contains(p, StringComparison.Ordinal)
                    ? $" Path: {p}"
                    : "";
                return Response.Failure(request.Id, ErrorCode.InvalidArguments, $"Invalid params: {e.Message}{path}");
            }
        }

        Response? RunStep()
        {
            if (context is null)
            {
                drawing = getActiveDrawing();
                if (drawing is null)
                {
                    return Response.Failure(request.Id, ErrorCode.NotReady, "No drawing is open in AutoCAD.");
                }

                context = new HandlerContext<TDrawing>(request.Id, drawing, cancellationToken, progress);
                drawingName = nameOf(drawing);
            }
            else if (drawing is null)
            {
                // Not Busy, which means that the request did not run.
                var changes = entry.ChangesDrawing ? " Earlier steps may already have changed it." : "";
                return Response.Failure(
                    request.Id,
                    ErrorCode.HandlerFailed,
                    $"The drawing was closed before the request finished.{changes}");
            }

            using var drawingLock = entry.ChangesDrawing ? lockDrawing(context.Drawing) : null;
            return run!(context);
        }
    }

    /// <summary>
    /// Does one piece of a request's work. Numbers become text with a point, whatever the user's
    /// language, even in the error's message. The user's format is back before this returns,
    /// because AutoCAD and other plugins use the same thread.
    /// </summary>
    private Response? Protect(Request request, Func<Response?> work, CancellationToken cancellationToken)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            return work();
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            log($"Request {request.Id} ({request.Method}) failed: {ExceptionText.ForLog(e)}");
            return Response.Failure(request.Id, ErrorCode.HandlerFailed, $"{e.GetType().Name}: {e.Message}");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private sealed record Entry(
        bool ChangesDrawing, Func<JsonElement, Func<HandlerContext<TDrawing>, Response?>> Read);
}
