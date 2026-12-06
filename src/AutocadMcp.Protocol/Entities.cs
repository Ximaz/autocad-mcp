using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutocadMcp.Protocol;

/// <summary>
/// The filters of query_entities and delete_entities, combined with AND, in one space. Without
/// filters, every entity of model space matches.
/// </summary>
public abstract record EntityFilter : IJsonOnDeserialized
{
    /// <summary>DXF names, ignoring case.</summary>
    public IReadOnlyList<string>? Types { get; init; }

    public IReadOnlyList<string>? Layers { get; init; }

    /// <summary>Only inserts of this block, by its name, even for a dynamic block.</summary>
    public string? Block { get; init; }

    public EntityWindow? Window { get; init; }

    /// <summary>Model, or a layout's name. Model if missing.</summary>
    public string? Space { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => OnDeserialized();

    /// <exception cref="JsonException">A value is wrong.</exception>
    protected virtual void OnDeserialized()
    {
        // The server refuses them, but AutoCAD would fail without saying why.
        if (Types?.Any(name => name is null) == true || Layers?.Any(name => name is null) == true)
        {
            throw new JsonException("types and layers can't have null names.");
        }

        if (Window is { } window && (window.MinX > window.MaxX || window.MinY > window.MaxY))
        {
            throw new JsonException("window: minX and minY must not be more than maxX and maxY.");
        }
    }
}

/// <summary>The params of query_entities (TOOL-04): one page of the matching entities, in the space's order.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EntityQuery : EntityFilter
{
    public const string Method = "query_entities";

    /// <summary>The most entities in a page: the server's page size (SRV-06).</summary>
    public const int MaxLimit = 50;

    // After the filters, like before they had their own type.
    [JsonPropertyOrder(1)]
    public required int Offset { get; init; }

    [JsonPropertyOrder(1)]
    public required int Limit { get; init; }

    protected override void OnDeserialized()
    {
        if (Offset < 0)
        {
            throw new JsonException($"offset must be 0 or more (got {Offset}).");
        }

        if (Limit is < 1 or > MaxLimit)
        {
            throw new JsonException($"limit must be from 1 to {MaxLimit} (got {Limit}).");
        }

        base.OnDeserialized();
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
    public static string NotAHandle(int index, string? text) => $"handles[{index}]: {EntityHandle.Problem(text)}";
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

/// <summary>The params of create_entities (TOOL-06): one chunk of the call's items.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EntityCreation
{
    public const string Method = "create_entities";

    /// <summary>The most items in a call.</summary>
    public const int MaxItems = 100_000;

    public required IReadOnlyList<NewEntity> Items { get; init; }

    /// <summary>A layout's name, or null for model space.</summary>
    public string? Space { get; init; }

    public bool CreateMissingLayers { get; init; }
}

/// <summary>
/// One item of create_entities, with the fields that get_entities gives for its type. The server's
/// tool takes it as it is, so its descriptions are in the tool's input schema.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NewEntity
{
    // The fields of each type, the needed ones first. The others must be missing.
    private static readonly Dictionary<EntityType, (string[] Needed, string[] Optional)> Fields = new()
    {
        [EntityType.Line] = (["start", "end"], []),
        [EntityType.Circle] = (["center", "radius"], []),
        [EntityType.Arc] = (["center", "radius", "startAngle", "endAngle"], []),
        [EntityType.Lwpolyline] = (["vertices"], ["bulges", "closed"]),
        [EntityType.Text] = (["content", "position"], ["height", "rotation"]),
        [EntityType.Mtext] = (["content", "position"], ["height", "rotation"]),
        [EntityType.Insert] = (["block", "position"], ["rotation", "scale", "attributes"]),
    };

    [JsonConverter(typeof(EntityTypeConverter))]
    public required EntityType Type { get; init; }

    [Description("The current layer if missing.")]
    [MaxLength(255)]
    public string? Layer { get; init; }

    [Description("ByLayer, ByBlock, red, yellow, green, cyan, blue, magenta, white, a color number from 1 to 255, or \"r,g,b\" for a true color. The current color if missing.")]
    [MaxLength(20)]
    public string? Color { get; init; }

    [Description("ByLayer, ByBlock or a linetype loaded in the drawing. The current linetype if missing.")]
    [MaxLength(255)]
    public string? Linetype { get; init; }

    [Description("LINE. Every point is [x, y] or [x, y, z] in the drawing's coordinates (WCS).")]
    public IReadOnlyList<double>? Start { get; init; }

    [Description("LINE.")]
    public IReadOnlyList<double>? End { get; init; }

    [Description("CIRCLE and ARC.")]
    public IReadOnlyList<double>? Center { get; init; }

    [Description("CIRCLE and ARC: more than 0.")]
    public double? Radius { get; init; }

    [Description("ARC, in degrees, counterclockwise from the X axis.")]
    public double? StartAngle { get; init; }

    [Description("ARC, in degrees, counterclockwise from the X axis.")]
    public double? EndAngle { get; init; }

    [Description("LWPOLYLINE: 2 points or more, all with the same z.")]
    public IReadOnlyList<IReadOnlyList<double>>? Vertices { get; init; }

    [Description("LWPOLYLINE: the bulge of the segment after each vertex, 0 for a straight one. All straight if missing.")]
    public IReadOnlyList<double>? Bulges { get; init; }

    [Description("LWPOLYLINE. False if missing.")]
    public bool? Closed { get; init; }

    [Description("TEXT (one line) and MTEXT: plain text.")]
    public string? Content { get; init; }

    [Description("TEXT: the start of its baseline. MTEXT: its top-left corner. INSERT: its insertion point.")]
    public IReadOnlyList<double>? Position { get; init; }

    [Description("TEXT and MTEXT: more than 0. The current text height if missing.")]
    public double? Height { get; init; }

    [Description("TEXT, MTEXT and INSERT, in degrees, counterclockwise from the X axis. 0 if missing.")]
    public double? Rotation { get; init; }

    [Description("INSERT: a block of the drawing.")]
    [MaxLength(255)]
    public string? Block { get; init; }

    [Description("INSERT: [x, y, z] scale factors, without 0. [1, 1, 1] if missing.")]
    public IReadOnlyList<double>? Scale { get; init; }

    [Description("INSERT: values for some of the block's attributes. The others get the block's default values.")]
    public IReadOnlyList<AttributeValue>? Attributes { get; init; }

    /// <summary>What is wrong with the item, without looking at the drawing, or null.</summary>
    public string? Problem()
    {
        var type = JsonNamingPolicy.SnakeCaseUpper.ConvertName(Type.ToString());
        var given = new Dictionary<string, object?>
        {
            ["start"] = Start,
            ["end"] = End,
            ["center"] = Center,
            ["radius"] = Radius,
            ["startAngle"] = StartAngle,
            ["endAngle"] = EndAngle,
            ["vertices"] = Vertices,
            ["bulges"] = Bulges,
            ["closed"] = Closed,
            ["content"] = Content,
            ["position"] = Position,
            ["height"] = Height,
            ["rotation"] = Rotation,
            ["block"] = Block,
            ["scale"] = Scale,
            ["attributes"] = Attributes,
        };
        var (needed, optional) = Fields[Type];
        if (needed.Any(name => given[name] is null))
        {
            return $"{type} needs {string.Join(", ", needed)}.";
        }

        if (given.FirstOrDefault(field => field.Value is not null && !needed.Contains(field.Key) && !optional.Contains(field.Key)).Key is { } other)
        {
            return $"{type} has no {other}.";
        }

        return Point("start", Start) ?? Point("end", End) ?? Point("center", Center) ?? Point("position", Position)
            ?? (Radius <= 0 ? "radius must be more than 0." : null)
            ?? (Height <= 0 ? "height must be more than 0." : null)
            ?? VerticesProblem()
            ?? (Content is { } content && string.IsNullOrWhiteSpace(content) ? "content can't be empty." : null)
            ?? (Type == EntityType.Text && Content!.AsSpan().IndexOfAny('\n', '\r') >= 0 ? "TEXT has one line: use MTEXT for several." : null)
            ?? (Scale is { } scale && (scale.Count != 3 || scale.Contains(0)) ? "scale must be [x, y, z], without 0." : null);
    }

    internal static string? Point(string name, IReadOnlyList<double>? point) =>
        point is null or { Count: 2 or 3 } ? null : $"{name} must be [x, y] or [x, y, z].";

    private string? VerticesProblem()
    {
        if (Vertices is null)
        {
            return null;
        }

        if (Vertices.Count < 2)
        {
            return "vertices must have 2 points or more.";
        }

        for (var i = 0; i < Vertices.Count; i++)
        {
            if (Point($"vertices[{i}]", Vertices[i]) is { } problem)
            {
                return problem;
            }
        }

        if (Vertices.Select(vertex => vertex.Count == 3 ? vertex[2] : 0).Distinct().Count() > 1)
        {
            return "every vertex must have the same z: a LWPOLYLINE is flat.";
        }

        return Bulges is { } bulges && bulges.Count != Vertices.Count ? "bulges must have one number per vertex." : null;
    }
}

/// <summary>The params of modify_entities (TOOL-07): one chunk of the call's items.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EntityChanges
{
    public const string Method = "modify_entities";

    /// <summary>The most items in a call.</summary>
    public const int MaxItems = 100_000;

    public required IReadOnlyList<EntityChange> Items { get; init; }
}

/// <summary>
/// One item of modify_entities: the changes of one entity. The server's tool takes it as it is, so
/// its descriptions are in the tool's input schema.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EntityChange
{
    [Description("The entity's handle, like query_entities gives it.")]
    public required string Handle { get; init; }

    [Description("A layer of the drawing.")]
    [MaxLength(255)]
    public string? Layer { get; init; }

    [Description("ByLayer, ByBlock, red, yellow, green, cyan, blue, magenta, white, a color number from 1 to 255, or \"r,g,b\" for a true color.")]
    [MaxLength(20)]
    public string? Color { get; init; }

    [Description("ByLayer, ByBlock or a linetype loaded in the drawing.")]
    [MaxLength(255)]
    public string? Linetype { get; init; }

    [Description("ByLayer, ByBlock, Default, or millimeters as text, like \"0.25\".")]
    [MaxLength(20)]
    public string? Lineweight { get; init; }

    [Description("Moves it by [dx, dy] or [dx, dy, dz].")]
    public IReadOnlyList<double>? Move { get; init; }

    [Description("Rotates it about center, like ROTATE.")]
    public Rotation? Rotate { get; init; }

    [Description("Scales it about center, like SCALE.")]
    public Scaling? Scale { get; init; }

    [Description("TEXT (one line) and MTEXT: the new plain text.")]
    public string? Content { get; init; }

    [Description("INSERT: new values for some of its attributes.")]
    [MinLength(1)]
    public IReadOnlyList<AttributeValue>? Attributes { get; init; }

    /// <summary>What is wrong with the item, without looking at the drawing, or null.</summary>
    public string? Problem()
    {
        if (EntityHandle.Problem(Handle) is { } problem)
        {
            return problem;
        }

        // One at most: in what order to do several would be a guess.
        var transforms = new object?[] { Move, Rotate, Scale }.Count(transform => transform is not null);
        if (transforms == 0 && this is { Layer: null, Color: null, Linetype: null, Lineweight: null, Content: null, Attributes: null })
        {
            return "Nothing to change: give layer, color, linetype, lineweight, move, rotate, scale, content or attributes.";
        }

        return (transforms > 1 ? "Give move, rotate and scale in separate items: they are done in the items' order." : null)
            ?? NewEntity.Point("move", Move) ?? NewEntity.Point("rotate.center", Rotate?.Center) ?? NewEntity.Point("scale.center", Scale?.Center)
            ?? (Scale?.Factor <= 0 ? "scale.factor must be more than 0." : null)
            ?? (Content is { } content && string.IsNullOrWhiteSpace(content) ? "content can't be empty." : null);
    }
}

/// <summary>A rotation of modify_entities.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Rotation
{
    [Description("[x, y] or [x, y, z].")]
    public required IReadOnlyList<double> Center { get; init; }

    [Description("In degrees, counterclockwise.")]
    public required double Angle { get; init; }
}

/// <summary>A scaling of modify_entities.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Scaling
{
    [Description("[x, y] or [x, y, z].")]
    public required IReadOnlyList<double> Center { get; init; }

    [Description("More than 0: 2 doubles its size.")]
    public required double Factor { get; init; }
}

/// <summary>
/// The params of match_entities, which delete_entities (TOOL-08) sends first when it is given
/// filters: the handles of the matching entities, only if they are exactly <see cref="ExpectedCount"/>.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EntityMatch : EntityFilter
{
    public const string Method = "match_entities";

    [JsonPropertyOrder(1)]
    public required int ExpectedCount { get; init; }

    /// <summary>
    /// The error's message when the count is different. Without the real count, so that the
    /// model can't just call again with it: it has to look at what the filters match.
    /// </summary>
    public static string Mismatch(int expectedCount) =>
        $"The filters don't match exactly {expectedCount} entities, so nothing was deleted. Run query_entities with the same filters to see what they match.";
}

/// <summary>The result of match_entities, in the space's order.</summary>
public sealed record EntityHandles
{
    public required IReadOnlyList<string> Handles { get; init; }
}

/// <summary>The params of delete_entities (TOOL-08): one chunk of the handles to delete.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EntityDeletion
{
    public const string Method = "delete_entities";

    /// <summary>The most entities in a call.</summary>
    public const int MaxItems = 100_000;

    public required IReadOnlyList<string> Handles { get; init; }
}

/// <summary>One attribute value of an INSERT to create.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AttributeValue
{
    [MaxLength(255)]
    public required string Tag { get; init; }

    public required string Value { get; init; }
}

/// <summary>The types that create_entities makes. Written as their DXF name in JSON, like LWPOLYLINE.</summary>
public enum EntityType
{
    Line,
    Circle,
    Arc,
    Lwpolyline,
    Text,
    Mtext,
    Insert,
}

/// <summary>On the property, for the same reason as <see cref="LayerActionConverter"/>.</summary>
public sealed class EntityTypeConverter()
    : JsonStringEnumConverter<EntityType>(JsonNamingPolicy.SnakeCaseUpper, allowIntegerValues: false);
