using System.ComponentModel;
using System.Text.Json;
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

/// <summary>
/// The params of open_drawing (TOOL-11), which takes no drawing (SRV-12): it opens one, or
/// selects it if it is open, and gives its <see cref="OpenedDrawing"/>.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DrawingOpening : IJsonOnDeserialized
{
    public const string Method = "open_drawing";

    /// <summary>A full path (SEC-03).</summary>
    public required string Path { get; init; }

    // The server checked it, but the plugin is the one that opens the file (SEC-03). "required"
    // lets null in, and .NET 8 calls this before it checks that path is there.
    void IJsonOnDeserialized.OnDeserialized() =>
        FileRules.Check(Path ?? throw new JsonException("path must not be null."), [FilePaths.Drawing]);
}

/// <summary>
/// The params of new_drawing (TOOL-11), which takes no drawing (SRV-12): it creates one and
/// gives its <see cref="OpenedDrawing"/>.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DrawingCreation : IJsonOnDeserialized
{
    public const string Method = "new_drawing";

    /// <summary>A template's full path (SEC-03), or null for the user's default one.</summary>
    public string? Template { get; init; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Template is not null)
        {
            FileRules.Check(Template, [FilePaths.Template, FilePaths.Drawing]);
        }
    }
}

/// <summary>The result of open_drawing and new_drawing: the drawing that the conversation now uses.</summary>
public sealed record OpenedDrawing
{
    /// <summary>Like <see cref="ListedDrawing.Id"/>.</summary>
    public required string Id { get; init; }

    /// <summary>Like <see cref="ListedDrawing.Name"/>.</summary>
    public required string Name { get; init; }

    /// <summary>True if open_drawing found it open, and only selected it.</summary>
    public bool? AlreadyOpen { get; init; }
}

/// <summary>The params of save_drawing (TOOL-11).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DrawingSave : IJsonOnDeserialized
{
    public const string Method = "save_drawing";

    /// <summary>A full path (SEC-03), or null for the drawing's own file.</summary>
    public string? Path { get; init; }

    /// <summary>Replaces an existing file that isn't the drawing's own.</summary>
    public required bool Overwrite { get; init; }

    /// <summary>The rules of save_drawing, apart from AutoCAD: why it can't save there, or null.</summary>
    /// <param name="ownPath">The drawing's file in normal form, or null if it was never saved.</param>
    /// <param name="readOnly">True if AutoCAD opened the drawing read-only.</param>
    /// <param name="exists">Says if a file exists.</param>
    /// <param name="openElsewhere">Says if another drawing open in AutoCAD has this file.</param>
    public string? Problem(string? ownPath, bool readOnly, Func<string, bool> exists, Func<string, bool> openElsewhere)
    {
        ArgumentNullException.ThrowIfNull(exists);
        ArgumentNullException.ThrowIfNull(openElsewhere);
        if ((Path ?? ownPath) is not { } target)
        {
            return "This drawing was never saved: ask the user where to save it, then give that path.";
        }

        var own = target.Equals(ownPath, StringComparison.OrdinalIgnoreCase);
        return own && readOnly ? $"{target} is open read-only in AutoCAD: to save a copy, ask the user for another path."
            : !own && openElsewhere(target) ? $"{target} is open in AutoCAD as another drawing: ask the user for another path."
            : !own && !Overwrite && exists(target) ? $"{target} already exists. To replace it, ask the user first, then give overwrite: true."
            : null;
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Path is not null)
        {
            FileRules.Check(Path, [FilePaths.Drawing]);
        }
    }
}

/// <summary>The result of save_drawing. The server gives it to the model as it is.</summary>
public sealed record SavedDrawing
{
    [Description("The file it was saved to.")]
    public required string Path { get; init; }
}

internal static class FileRules
{
    public static void Check(string path, IReadOnlyList<string> extensions)
    {
        if (!FilePaths.TryNormalize(path, extensions, out _, out var problem))
        {
            throw new JsonException(problem);
        }
    }
}
