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

/// <summary>The params of get_entities (TOOL-05): the handles of one page.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EntityDetailsQuery : IJsonOnDeserialized
{
    public const string Method = "get_entities";

    /// <summary>The most handles in a request: the server's page size (SRV-06).</summary>
    public const int MaxHandles = 50;

    public required IReadOnlyList<string> Handles { get; init; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Handles is null or { Count: 0 or > MaxHandles })
        {
            throw new JsonException($"handles must have 1 to {MaxHandles} items (got {Handles?.Count ?? 0}).");
        }

        for (var i = 0; i < Handles.Count; i++)
        {
            if (!EntityHandle.TryParse(Handles[i], out _))
            {
                throw new JsonException(NotAHandle(i, Handles[i]));
            }
        }
    }

    /// <summary>The message for a handle that <see cref="EntityHandle.TryParse"/> refuses.</summary>
    public static string NotAHandle(int index, string? text) =>
        $"handles[{index}]: \"{text}\" isn't a handle. A handle has 1 to 16 hexadecimal digits, like 1F3.";
}

/// <summary>The result of get_entities: the entities in the order of their handles.</summary>
public sealed record EntityDetailsList
{
    public required IReadOnlyList<EntityDetails> Entities { get; init; }
}

/// <summary>
/// One entity, or the error of its handle. The server gives it to the model as it is, so its
/// descriptions are in the tool's output schema.
/// </summary>
public sealed record EntityDetails
{
    /// <summary>The most vertices given for a polyline.</summary>
    public const int MaxVertices = 100;

    /// <summary>The most characters given for a text, and for each attribute value.</summary>
    public const int MaxContent = 1000;

    [Description("As it was asked.")]
    public required string Handle { get; init; }

    [Description("not_found if the drawing has no entity with this handle, or it was erased. Then no other field is given.")]
    public ErrorCode? Error { get; init; }

    [Description("DXF name, like LINE or INSERT. Other types than those below only have the common fields.")]
    public string? Type { get; init; }

    public string? Layer { get; init; }

    [Description("ByLayer, ByBlock, red, yellow, green, cyan, blue, magenta or white for 1 to 7, the color number for 8 to 255, or \"r,g,b\" for a true color.")]
    public string? Color { get; init; }

    [Description("ByLayer, ByBlock or a linetype's name.")]
    public string? Linetype { get; init; }

    [Description("ByLayer, ByBlock, Default, or millimeters, like 0.25.")]
    public string? Lineweight { get; init; }

    [Description("LINE. Every point is [x, y, z] in the drawing's coordinates (WCS).")]
    public IReadOnlyList<double>? Start { get; init; }

    [Description("LINE.")]
    public IReadOnlyList<double>? End { get; init; }

    [Description("CIRCLE and ARC.")]
    public IReadOnlyList<double>? Center { get; init; }

    [Description("CIRCLE and ARC.")]
    public double? Radius { get; init; }

    [Description("ARC, in degrees, counterclockwise from the X axis.")]
    public double? StartAngle { get; init; }

    [Description("ARC, in degrees, counterclockwise from the X axis.")]
    public double? EndAngle { get; init; }

    [Description("LWPOLYLINE: the first 100 vertices.")]
    public IReadOnlyList<IReadOnlyList<double>>? Vertices { get; init; }

    [Description("LWPOLYLINE: how many vertices it has.")]
    public int? VertexCount { get; init; }

    [Description("LWPOLYLINE: the bulge of the segment after each vertex given (0 for a straight one), only if one isn't straight.")]
    public IReadOnlyList<double>? Bulges { get; init; }

    [Description("LWPOLYLINE.")]
    public bool? Closed { get; init; }

    [Description("TEXT and MTEXT: the first 1,000 characters, MTEXT without its formatting codes.")]
    public string? Content { get; init; }

    [Description("TEXT and MTEXT: the whole content's length, only if it was cut.")]
    public int? ContentLength { get; init; }

    [Description("TEXT, MTEXT and INSERT: the insertion point.")]
    public IReadOnlyList<double>? Position { get; init; }

    [Description("TEXT and MTEXT.")]
    public double? Height { get; init; }

    [Description("TEXT, MTEXT and INSERT, in degrees, counterclockwise from the X axis.")]
    public double? Rotation { get; init; }

    [Description("INSERT: the block's name, even for a dynamic block.")]
    public string? Block { get; init; }

    [Description("INSERT: [x, y, z] scale factors.")]
    public IReadOnlyList<double>? Scale { get; init; }

    [Description("INSERT: the attribute values by tag, each cut to 1,000 characters.")]
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }
}
