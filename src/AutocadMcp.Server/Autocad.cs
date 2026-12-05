using System.Text.Json;
using AutocadMcp.Protocol;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>How tools use AutoCAD, through the plugin.</summary>
internal static class Autocad
{
    /// <summary>
    /// Runs one of the plugin's methods. Connects first if needed: the server starts without
    /// AutoCAD, and reconnects after losing it. Never sends the request twice.
    /// </summary>
    /// <param name="server">The tool's own parameter, which the SDK fills in.</param>
    /// <param name="method">If the plugin doesn't have it, it answers that it is older than this server.</param>
    /// <param name="parameters">A JSON object.</param>
    /// <param name="timeoutMs">For the whole request, including connecting.</param>
    /// <param name="cancellationToken">The tool's token.</param>
    /// <returns>The plugin's result.</returns>
    /// <exception cref="ToolException">The plugin's error, or the connection's.</exception>
    public static async Task<JsonElement> RunAsync(
        McpServer server, string method, JsonElement parameters, int timeoutMs, CancellationToken cancellationToken)
    {
        var plugin = server.Services!.GetRequiredService<PipeClient>();
        var response = await plugin.SendAsync(method, parameters, timeoutMs, progress: null, cancellationToken);

        // A cancelled call has no result.
        cancellationToken.ThrowIfCancellationRequested();
        return response.Error is { } error
            ? throw new ToolException(error)
            : response.Result ?? throw new InvalidOperationException("The plugin's answer has no result.");
    }

    /// <summary>
    /// The items per request of a batch method (SRV-05), so that frames stay small and each
    /// request ends in a bounded time.
    /// </summary>
    public const int ChunkSize = 1_000;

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
    /// <param name="server">The tool's own parameter, which the SDK fills in.</param>
    /// <param name="method">The plugin's method, which answers a <see cref="BatchResult"/>.</param>
    /// <param name="items">All the call's items.</param>
    /// <param name="makeParams">The params of one request, a JSON object, with these items.</param>
    /// <param name="timeoutMs">For each request, including connecting.</param>
    /// <param name="progress">Gets the progress of the whole call, on the thread that reads the plugin's answers.</param>
    /// <param name="cancellationToken">The tool's token.</param>
    public static async Task<BatchResult> RunBatchAsync<TItem>(
        McpServer server,
        string method,
        IReadOnlyList<TItem> items,
        Func<TItem[], JsonElement> makeParams,
        int timeoutMs,
        IProgress<Progress>? progress,
        CancellationToken cancellationToken)
    {
        var plugin = server.Services!.GetRequiredService<PipeClient>();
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

            var offset = sent;
            var overall = progress is null ? null : new Overall(progress, offset, items.Count);
            var response = await plugin.SendAsync(method, makeParams(chunk), timeoutMs, overall, cancellationToken);
            sent += chunk.Length;
            if (response.Error is { } error)
            {
                failed.AddRange(Enumerable.Range(offset, chunk.Length)
                    .Select(index => new ItemError { Index = index, Code = error.Code, Message = error.Message }));
                continue;
            }

            var result = response.Result?.Deserialize(ProtocolJsonContext.Default.BatchResult)
                ?? throw new InvalidOperationException("The plugin's answer has no result.");
            ok += result.Ok;
            failed.AddRange(result.Failed.Select(item => item with { Index = offset + item.Index }));
            created.AddRange(result.Created.Select(item => item with { Index = offset + item.Index }));
        }

        return new BatchResult
        {
            Total = items.Count,
            Ok = ok,
            Skipped = items.Count - sent,
            Failed = failed,
            Created = created,
        };
    }

    private sealed class Overall(IProgress<Progress> progress, int offset, int total) : IProgress<Progress>
    {
        public void Report(Progress value) => progress.Report(value with { Done = offset + value.Done, Total = total });
    }
}
