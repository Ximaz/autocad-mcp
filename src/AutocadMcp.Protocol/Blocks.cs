using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutocadMcp.Protocol;

/// <summary>
/// The params of list_blocks (TOOL-09): one page of the block table, in its order, without the
/// layouts' blocks.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BlockListParams : IJsonOnDeserialized
{
    public const string Method = "list_blocks";

    /// <summary>The most blocks in a page: the server's page size (SRV-06).</summary>
    public const int MaxLimit = 50;

    public required int Offset { get; init; }
    public required int Limit { get; init; }

    /// <summary>Also the blocks whose name starts with *, like the copies of dynamic blocks.</summary>
    public required bool IncludeAnonymous { get; init; }

    /// <summary>Counts the inserts of model space and the layouts: a full scan.</summary>
    public required bool WithReferenceCounts { get; init; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Offset < 0)
        {
            throw new JsonException($"offset must be 0 or more (got {Offset}).");
        }

        if (Limit is < 1 or > MaxLimit)
        {
            throw new JsonException($"limit must be from 1 to {MaxLimit} (got {Limit}).");
        }
    }
}

/// <summary>The result of list_blocks.</summary>
public sealed record BlockList
{
    /// <summary>How many blocks the list has, without the layouts' and maybe the anonymous ones.</summary>
    public required int Total { get; init; }

    /// <summary>The page's blocks.</summary>
    public required IReadOnlyList<BlockInfo> Blocks { get; init; }
}

/// <summary>
/// One block definition. The server gives it to the model as it is, so its descriptions are in
/// the tool's output schema.
/// </summary>
public sealed record BlockInfo
{
    public required string Name { get; init; }

    [Description("How many entities it has.")]
    public required int Entities { get; init; }

    [Description("[x, y, z]: the block's point that an insert puts at its position.")]
    public required IReadOnlyList<double> BasePoint { get; init; }

    [Description("The attributes that create_entities can set, in their order. Missing if it has none.")]
    public IReadOnlyList<BlockAttributeInfo>? Attributes { get; init; }

    [Description("How many inserts of it model space and the layouts have, dynamic ones included. Only with withReferenceCounts.")]
    public int? References { get; init; }
}

/// <summary>One attribute definition of a block.</summary>
public sealed record BlockAttributeInfo
{
    public required string Tag { get; init; }

    [Description("What AutoCAD asks for it. Missing if empty.")]
    public string? Prompt { get; init; }

    [Description("Its value in a new insert, cut to 1,000 characters. Missing if empty.")]
    public string? Default { get; init; }
}

/// <summary>
/// The params of import_blocks (TOOL-10): copies block definitions from a library drawing into
/// the drawing. The library is read on the side, never in the editor, and never saved.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BlockImport : IJsonOnDeserialized
{
    public const string Method = "import_blocks";

    public const string BothGiven = "Give blocks or wholeDrawing, not both.";

    public const string EmptyName = "blocks can't have empty names.";

    /// <summary>The library's full path (SEC-03).</summary>
    public required string Path { get; init; }

    /// <summary>The blocks to copy, or null for all those that list_blocks would list.</summary>
    public IReadOnlyList<string>? Blocks { get; init; }

    /// <summary>The library is one symbol: its model space becomes one block, named after the file.</summary>
    public required bool WholeDrawing { get; init; }

    /// <summary>Replaces the drawing's blocks that have the same names, instead of keeping them.</summary>
    public required bool ReplaceExisting { get; init; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        // The server checked it, but the plugin is the one that opens the file (SEC-03).
        if (!FilePaths.TryNormalize(Path, [FilePaths.Drawing], out _, out var problem))
        {
            throw new JsonException(problem);
        }

        if (WholeDrawing && Blocks is not null)
        {
            throw new JsonException(BothGiven);
        }

        if (Blocks is { Count: 0 })
        {
            throw new JsonException("blocks can't be empty: leave it out for all the blocks.");
        }

        if (Blocks?.Any(string.IsNullOrEmpty) == true)
        {
            throw new JsonException(EmptyName);
        }
    }
}

/// <summary>The result of import_blocks. The server gives it to the model as it is.</summary>
public sealed record ImportedBlocks
{
    [Description("The blocks copied into the drawing, replaced ones included.")]
    public required IReadOnlyList<string> Imported { get; init; }

    [Description("The blocks that the drawing already had, kept as they were.")]
    public required IReadOnlyList<string> Skipped { get; init; }

    [Description("Only if the lists are cut: how many blocks there are.")]
    public string? Note { get; init; }
}
