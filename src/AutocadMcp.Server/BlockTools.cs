using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using AutocadMcp.Protocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>Tools about blocks.</summary>
internal static class BlockTools
{
    [McpServerTool(
        Name = "list_blocks", Title = "List blocks", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Lists the blocks of this conversation's drawing, a page at a time: name, entity count, base point, and "
        + "the attributes that create_entities can set, with their prompt and default value.")]
    public static async Task<Page<BlockInfo>> ListBlocks(
        RequestContext<CallToolRequestParams> call,
        [Description("The first block to give, from 0.")]
        [Range(0, int.MaxValue)]
        int offset = 0,
        [Description("The most blocks to give. A page may have fewer, to stay short.")]
        [Range(1, BlockListParams.MaxLimit)]
        int limit = BlockListParams.MaxLimit,
        [Description("Also the anonymous blocks, whose name starts with *, like the copies of dynamic blocks.")]
        bool includeAnonymous = false,
        [Description("Also count the inserts of each block. Slower: it reads the whole drawing.")]
        bool withReferenceCounts = false,
        CancellationToken cancellationToken = default)
    {
        var parameters = new BlockListParams
        {
            Offset = offset,
            Limit = limit,
            IncludeAnonymous = includeAnonymous,
            WithReferenceCounts = withReferenceCounts,
        };
        var result = await Autocad.RunAsync(
            call,
            BlockListParams.Method,
            JsonSerializer.SerializeToElement(parameters, ProtocolJsonContext.Default.BlockListParams),
            cancellationToken);
        var list = result.Deserialize(ProtocolJsonContext.Default.BlockList)
            ?? throw new InvalidOperationException("The plugin's result is null.");
        return Results.Page(list.Blocks, offset, list.Total);
    }
}
