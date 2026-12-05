using System.ComponentModel;
using System.Text.Json.Serialization;

namespace AutocadMcp.Protocol;

/// <summary>The params of a method that takes none. Any property is refused.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NoParams;

/// <summary>
/// A summary of the drawing, from the plugin's get_drawing_info method. The server gives it to
/// the model as it is, so its descriptions are in the tool's output schema.
/// </summary>
public sealed record DrawingInfo
{
    /// <summary>The plugin's method that returns it. Takes <see cref="NoParams"/>.</summary>
    public const string Method = "get_drawing_info";

    [Description("File name.")]
    public required string Name { get; init; }

    [Description("Full path. Missing if the drawing was never saved.")]
    public string? Path { get; init; }

    [Description("True if it changed since it was last saved (DBMOD). Missing if it isn't the active drawing: AutoCAD only gives it for that one.")]
    public bool? Modified { get; init; }

    [Description("INSUNITS code.")]
    public required int Insunits { get; init; }

    [Description("Drawing units, from INSUNITS.")]
    public required string Units { get; init; }

    [Description("Model space extents (EXTMIN, EXTMAX). Missing if model space is empty.")]
    public Extents? Extents { get; init; }

    [Description("Entities in model space.")]
    public required int Entities { get; init; }

    [Description("The 10 most common entity types in model space, by DXF name.")]
    public required IReadOnlyList<EntityTypeCount> EntityTypes { get; init; }

    public required int Layers { get; init; }

    [Description("Block definitions, without anonymous and layout blocks.")]
    public required int Blocks { get; init; }

    [Description("Paper space layouts, without Model.")]
    public required int Layouts { get; init; }

    public required string CurrentLayer { get; init; }

    public required IReadOnlyList<OpenDrawing> OpenDrawings { get; init; }

    [Description("ACADVER.")]
    public required string AutocadVersion { get; init; }

    [Description("AutoCAD's language (LOCALE).")]
    public required string Locale { get; init; }

    public required string PluginVersion { get; init; }

    public required int ProtocolVersion { get; init; }
}

public sealed record Extents
{
    [Description("[x, y, z]")]
    public required IReadOnlyList<double> Min { get; init; }

    [Description("[x, y, z]")]
    public required IReadOnlyList<double> Max { get; init; }
}

public sealed record EntityTypeCount
{
    public required string Type { get; init; }
    public required int Count { get; init; }
}

public sealed record OpenDrawing
{
    public required string Name { get; init; }
    public required bool Active { get; init; }
}

/// <summary>
/// The open drawings, from the plugin's list_drawings method, which takes <see cref="NoParams"/>
/// and no drawing (SRV-12).
/// </summary>
public sealed record DrawingList
{
    public const string Method = "list_drawings";

    public required IReadOnlyList<ListedDrawing> Drawings { get; init; }
}

public sealed record ListedDrawing
{
    /// <summary>Never used again for another drawing, even after AutoCAD restarts.</summary>
    public required string Id { get; init; }

    /// <summary>The full path, or the name if the drawing was never saved.</summary>
    public required string Name { get; init; }

    /// <summary>True for the drawing selected in AutoCAD.</summary>
    public required bool Active { get; init; }
}
