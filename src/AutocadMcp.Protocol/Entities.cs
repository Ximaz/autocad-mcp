using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutocadMcp.Protocol;

/// <summary>
/// The params of query_entities (TOOL-04): the filters, combined with AND, and one page of the
/// matching entities, in the space's order.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EntityQuery : IJsonOnDeserialized
{
    public const string Method = "query_entities";

    /// <summary>The most entities in a page: the server's page size (SRV-06).</summary>
    public const int MaxLimit = 50;

    /// <summary>DXF names, ignoring case.</summary>
    public IReadOnlyList<string>? Types { get; init; }

    public IReadOnlyList<string>? Layers { get; init; }

    /// <summary>Only inserts of this block, by its name, even for a dynamic block.</summary>
    public string? Block { get; init; }

    public EntityWindow? Window { get; init; }

    /// <summary>Model, or a layout's name. Model if missing.</summary>
    public string? Space { get; init; }

    public required int Offset { get; init; }
    public required int Limit { get; init; }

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

        if (Window is { } window && (window.MinX > window.MaxX || window.MinY > window.MaxY))
        {
            throw new JsonException("window: minX and minY must not be more than maxX and maxY.");
        }
    }
}

/// <summary>A rectangle of the space, in its coordinates. The server's tool takes it as it is.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EntityWindow
{
    public required double MinX { get; init; }
    public required double MinY { get; init; }
    public required double MaxX { get; init; }
    public required double MaxY { get; init; }

    [Description("False or missing: only the entities fully inside. True: also those that cross its edge, by their bounding box, so it can also give entities near a corner.")]
    public bool Crossing { get; init; }
}

/// <summary>The result of query_entities.</summary>
public sealed record EntityList
{
    /// <summary>How many entities match.</summary>
    public required int Total { get; init; }

    /// <summary>How many of them have each DXF name.</summary>
    public required IReadOnlyDictionary<string, int> ByType { get; init; }

    /// <summary>How many of them are on each layer.</summary>
    public required IReadOnlyDictionary<string, int> ByLayer { get; init; }

    /// <summary>The page's entities.</summary>
    public required IReadOnlyList<EntityRow> Entities { get; init; }
}

/// <summary>One entity. The server gives it to the model as it is.</summary>
public sealed record EntityRow
{
    [Description("AutoCAD's handle, which other tools use to find it.")]
    public required string Handle { get; init; }

    [Description("DXF name, like LINE or INSERT.")]
    public required string Type { get; init; }

    public required string Layer { get; init; }
}
