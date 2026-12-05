using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using AutocadMcp.Protocol;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>Tools about layers.</summary>
internal static class LayerTools
{
    [McpServerTool(
        Name = "list_layers", Title = "List layers", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Lists the layers of this conversation's drawing, a page at a time: name, on, frozen, locked, color, "
        + "linetype, lineweight, plottable, and which one is current.")]
    public static async Task<Page<LayerInfo>> ListLayers(
        RequestContext<CallToolRequestParams> call,
        [Description("The first layer to give, from 0.")]
        [Range(0, int.MaxValue)]
        int offset = 0,
        [Description("The most layers to give. A page may have fewer, to stay short.")]
        [Range(1, LayerListParams.MaxLimit)]
        int limit = LayerListParams.MaxLimit,
        [Description("Also count the entities on each layer. Slower: it reads the whole drawing.")]
        bool withCounts = false,
        CancellationToken cancellationToken = default)
    {
        var parameters = new LayerListParams { Offset = offset, Limit = limit, WithCounts = withCounts };
        var result = await Autocad.RunAsync(
            call,
            LayerList.Method,
            JsonSerializer.SerializeToElement(parameters, ProtocolJsonContext.Default.LayerListParams),
            cancellationToken);
        var list = result.Deserialize(ProtocolJsonContext.Default.LayerList)
            ?? throw new InvalidOperationException("The plugin's result is null.");
        return Results.Page(list.Layers, offset, list.Total);
    }

    [McpServerTool(
        Name = "manage_layers", Title = "Manage layers", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Creates, updates (including renaming) and deletes layers of this conversation's drawing, in one call. "
        + "Each item is done or fails on its own, and the result says why each failed one did. Delete refuses "
        + "layers 0 and Defpoints, the current layer and layers in use.")]
    public static async Task<BatchSummary> ManageLayers(
        RequestContext<CallToolRequestParams> call,
        [Description("The changes, done in this order.")]
        IReadOnlyList<LayerChange> items,
        IProgress<ProgressNotificationValue> progress,
        CancellationToken cancellationToken = default) =>
        Results.Summarize(await Autocad.RunBatchAsync(
            call,
            LayerChanges.Method,
            items,
            chunk => JsonSerializer.SerializeToElement(new LayerChanges { Items = chunk }, ProtocolJsonContext.Default.LayerChanges),
            progress,
            cancellationToken));
}
