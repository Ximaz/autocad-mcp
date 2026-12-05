using System.Globalization;
using System.Text.Json;
using AutocadMcp.Protocol;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>How tools use AutoCAD, through the plugin.</summary>
internal static class Autocad
{
    /// <summary>
    /// The items per request of a batch method (SRV-05), so that frames stay small and each
    /// request ends in a bounded time.
    /// </summary>
    public const int ChunkSize = 1_000;

    // Like the plugin's (PROTO-06): the requests of a batch would each send their first one at once.
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Runs one of the plugin's methods that use no drawing, like
    /// <see cref="DrawingList.Method"/>, within AUTOCAD_MCP_TIMEOUT (SRV-07). Connects first if
    /// needed: the server starts without AutoCAD, and reconnects after losing it. Never sends
    /// the request twice.
    /// </summary>
    /// <param name="server">The tool's own parameter, which the SDK fills in.</param>
    /// <param name="method">If the plugin doesn't have it, it answers that it is older than this server.</param>
    /// <param name="parameters">A JSON object.</param>
    /// <param name="cancellationToken">The tool's token.</param>
    /// <returns>The plugin's result.</returns>
    /// <exception cref="ToolException">The plugin's error, or the connection's.</exception>
    public static Task<JsonElement> RunAsync(
        McpServer server, string method, JsonElement parameters, CancellationToken cancellationToken) =>
        RunAsync(server, method, parameters, null, cancellationToken);

    /// <summary>Like the other RunAsync, in the conversation's drawing (SRV-12).</summary>
    /// <param name="call">The tool's own parameter, which the SDK fills in.</param>
    /// <param name="method">Like in the other RunAsync.</param>
    /// <param name="parameters">A JSON object.</param>
    /// <param name="cancellationToken">The tool's token.</param>
    /// <exception cref="ToolException">
    /// Also <see cref="ToolErrors.NoDrawing"/> if the conversation has no drawing, and
    /// <see cref="ErrorCode.DrawingClosed"/> if its drawing was closed. Then nothing was done.
    /// </exception>
    public static Task<JsonElement> RunAsync(
        RequestContext<CallToolRequestParams> call, string method, JsonElement parameters, CancellationToken cancellationToken) =>
        RunAsync(call.Server, method, parameters, DrawingOf(call), cancellationToken);

    /// <summary>
    /// Runs one of the plugin's batch methods (PLG-04), in requests of <see cref="ChunkSize"/>
    /// items sent one after another, and merges their results with the items' indexes in the
    /// call. A request that fails doesn't stop the next ones: its items fail with its error.
    /// After a cancellation, no other request is sent, and their items are skipped.
    /// </summary>
    /// <remarks>
    /// MCP sends no answer to a cancelled call, so the result after a cancellation is for this
    /// server only, like the audit log (SRV-08).
    /// </remarks>
    /// <param name="call">The tool's own parameter, which the SDK fills in.</param>
    /// <param name="method">The plugin's method, which answers a <see cref="BatchResult"/>.</param>
    /// <param name="items">All the call's items.</param>
    /// <param name="makeParams">The params of one request, a JSON object, with these items.</param>
    /// <param name="progress">The tool's own parameter, which the SDK fills in (SRV-07).</param>
    /// <param name="cancellationToken">The tool's token.</param>
    /// <exception cref="ToolException">
    /// <see cref="ErrorCode.Timeout"/> if the whole call takes more than AUTOCAD_MCP_TIMEOUT
    /// (SRV-07). The request in progress is cancelled, no other one is sent, and the message
    /// says how many items were done. Like the other RunAsync for the conversation's drawing,
    /// which is the same for all the requests, even if it is closed between two.
    /// </exception>
    public static async Task<BatchResult> RunBatchAsync<TItem>(
        RequestContext<CallToolRequestParams> call,
        string method,
        IReadOnlyList<TItem> items,
        Func<TItem[], JsonElement> makeParams,
        IProgress<ProgressNotificationValue> progress,
        CancellationToken cancellationToken)
    {
        var drawing = DrawingOf(call);
        var plugin = call.Services!.GetRequiredService<PipeClient>();
        var timeout = call.Services!.GetRequiredService<Settings>().Timeout;
        var start = TimeProvider.System.GetTimestamp();
        var forward = Forward(progress, TimeProvider.System);
        var ok = 0;
        var sent = 0;
        List<ItemError> failed = [];
        List<CreatedObject> created = [];
        foreach (var chunk in items.Chunk(ChunkSize))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var left = timeout - TimeProvider.System.GetElapsedTime(start);
            if (left <= TimeSpan.Zero)
            {
                throw TimedOut(timeout, Result(), 0);
            }

            var offset = sent;
            var response = await plugin.SendAsync(
                method, makeParams(chunk), drawing.Id, Milliseconds(left), new Overall(forward, offset, items.Count), cancellationToken);
            Audit.Used(response);
            if (response.Error?.Code == ErrorCode.DrawingClosed)
            {
                throw Closed(drawing, Result());
            }

            sent += chunk.Length;
            if (response.Error is { } error)
            {
                failed.AddRange(Enumerable.Range(offset, chunk.Length)
                    .Select(index => new ItemError { Index = index, Code = error.Code, Message = error.Message }));
                if (error.Code == ErrorCode.Timeout)
                {
                    throw TimedOut(timeout, Result(), chunk.Length);
                }

                continue;
            }

            var result = response.Result?.Deserialize(ProtocolJsonContext.Default.BatchResult)
                ?? throw new InvalidOperationException("The plugin's answer has no result.");
            ok += result.Ok;
            failed.AddRange(result.Failed.Select(item => item with { Index = offset + item.Index }));
            created.AddRange(result.Created.Select(item => item with { Index = offset + item.Index }));
        }

        return Result();

        BatchResult Result() => new()
        {
            Total = items.Count,
            Ok = ok,
            Skipped = items.Count - sent,
            Failed = failed,
            Created = created,
        };
    }

    /// <summary>
    /// Sends the plugin's progress to the client, at most once every 500 ms, and always when it
    /// is done. The SDK drops it if the client gave no progress token.
    /// </summary>
    /// <remarks>Called by one thread at a time: the one that reads the plugin's answers.</remarks>
    public static IProgress<Progress> Forward(IProgress<ProgressNotificationValue> progress, TimeProvider time) =>
        new Forwarder(progress, time);

    private static int Milliseconds(TimeSpan time) => (int)Math.Ceiling(time.TotalMilliseconds);

    private static async Task<JsonElement> RunAsync(
        McpServer server, string method, JsonElement parameters, ChosenDrawing? drawing, CancellationToken cancellationToken)
    {
        var plugin = server.Services!.GetRequiredService<PipeClient>();
        var timeout = server.Services!.GetRequiredService<Settings>().Timeout;
        var response = await plugin.SendAsync(method, parameters, drawing?.Id, Milliseconds(timeout), progress: null, cancellationToken);
        Audit.Used(response);

        // A cancelled call has no result.
        cancellationToken.ThrowIfCancellationRequested();
        return response.Error is { } error
            ? throw (error.Code == ErrorCode.DrawingClosed && drawing is not null ? Closed(drawing, null) : new ToolException(error))
            : response.Result ?? throw new InvalidOperationException("The plugin's answer has no result.");
    }

    private static ChosenDrawing DrawingOf(RequestContext<CallToolRequestParams> call) =>
        call.Services!.GetRequiredService<Conversations>().DrawingOf(call)
        ?? throw new ToolException(ToolErrors.NoDrawing, "This conversation has no drawing yet, so nothing was done.");

    // The conversation keeps it, so that each call stops until the user chooses another one.
    private static ToolException Closed(ChosenDrawing drawing, BatchResult? result) =>
        new(
            ToolErrors.NameOf(ErrorCode.DrawingClosed),
            $"The drawing {drawing.Name}, which this conversation works in, was closed in AutoCAD"
            + (result is null or { Ok: 0, Failed.Count: 0 }
                ? ", so nothing was done."
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $". Of the {result.Total} items, {result.Ok} were done, {result.Failed.Count} failed, and {result.Skipped} were not done.")),
            result is null ? null : JsonSerializer.SerializeToElement(Results.Summarize(result), ToolCatalogue.SerializerOptions));

    // The items of the request that timed out may have been done: it was cancelled between two slices.
    private static ToolException TimedOut(TimeSpan timeout, BatchResult result, int maybeDone) =>
        new(
            ToolErrors.NameOf(ErrorCode.Timeout),
            string.Create(
                CultureInfo.InvariantCulture,
                $"AutoCAD did not finish within {timeout.TotalSeconds} s, so the rest was cancelled. "
                + $"Of the {result.Total} items, {result.Ok} were done, {result.Failed.Count - maybeDone} failed, "
                + $"{maybeDone} may have been done, and {result.Skipped} were not done."),
            JsonSerializer.SerializeToElement(Results.Summarize(result), ToolCatalogue.SerializerOptions));

    private sealed class Overall(IProgress<Progress> progress, int offset, int total) : IProgress<Progress>
    {
        public void Report(Progress value) => progress.Report(value with { Done = offset + value.Done, Total = total });
    }

    private sealed class Forwarder(IProgress<ProgressNotificationValue> progress, TimeProvider time) : IProgress<Progress>
    {
        private long? sent;

        public void Report(Progress value)
        {
            var now = time.GetTimestamp();
            if (value.Done < value.Total && sent is { } last && time.GetElapsedTime(last, now) < ProgressInterval)
            {
                return;
            }

            sent = now;
            progress.Report(new ProgressNotificationValue { Progress = value.Done, Total = value.Total, Message = value.Message });
        }
    }
}
