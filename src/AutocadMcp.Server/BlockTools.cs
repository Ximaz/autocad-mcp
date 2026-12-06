using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using AutocadMcp.Protocol;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>Tools about blocks.</summary>
internal static class BlockTools
{
    [McpServerTool(
        Name = "import_blocks", Title = "Import blocks", ReadOnly = false, Destructive = true, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Copies block definitions from a library drawing into this conversation's drawing, without inserting "
        + "them: create_entities can then insert them.")]
    public static async Task<ImportedBlocks> ImportBlocks(
        RequestContext<CallToolRequestParams> call,
        [Description("The library's full path, like C:\\Symboles\\elec.dwg.")]
        string path,
        [Description("The blocks to copy. All if missing.")]
        [MinLength(1)]
        string[]? blocks = null,
        [Description("The library is one symbol: copy its model space as one block named after the file.")]
        bool wholeDrawing = false,
        [Description("Replace the drawing's blocks that have the same names, which changes their inserts. Ask the user first.")]
        bool replaceExisting = false,
        CancellationToken cancellationToken = default)
    {
        if (wholeDrawing && blocks is not null)
        {
            throw new ToolException(ToolErrors.ValidationFailed, BlockImport.BothGiven);
        }

        // The schema lets an array of strings have null items.
        if (blocks?.Any(string.IsNullOrEmpty) == true)
        {
            throw new ToolException(ToolErrors.ValidationFailed, BlockImport.EmptyName);
        }

        var parameters = new BlockImport
        {
            Path = FilePolicy.Check(path, [FilePaths.Drawing], call.Services!.GetRequiredService<Settings>().AllowedFolders),
            Blocks = blocks,
            WholeDrawing = wholeDrawing,
            ReplaceExisting = replaceExisting,
        };
        var result = await Autocad.RunAsync(
            call,
            BlockImport.Method,
            JsonSerializer.SerializeToElement(parameters, ProtocolJsonContext.Default.BlockImport),
            cancellationToken);
        var all = result.Deserialize(ProtocolJsonContext.Default.ImportedBlocks)
            ?? throw new InvalidOperationException("The plugin's result is null.");

        // A library can have hundreds of blocks: at most a page of names, imported ones first (SRV-06).
        var total = all.Imported.Count + all.Skipped.Count;
        return Results.Fit(Math.Min(total, Results.MaxRows), 0, count => count == total ? all : all with
        {
            Imported = [.. all.Imported.Take(count)],
            Skipped = [.. all.Skipped.Take(Math.Max(0, count - all.Imported.Count))],
            Note = string.Create(
                CultureInfo.InvariantCulture,
                $"Only {count} of the {total} names are listed: {all.Imported.Count} imported, {all.Skipped.Count} skipped."),
        });
    }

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
