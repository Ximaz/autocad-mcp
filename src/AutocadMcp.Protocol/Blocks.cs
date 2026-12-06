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
