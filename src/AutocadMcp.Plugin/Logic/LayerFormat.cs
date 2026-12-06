using System.Globalization;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Logic;

/// <summary>The parts of list_layers and manage_layers that don't need AutoCAD.</summary>
internal static class LayerFormat
{
    // AutoCAD's names for the colors 1 to 7, in English whatever AutoCAD's language.
    private static readonly string[] ColorNames = ["red", "yellow", "green", "cyan", "blue", "magenta", "white"];

    // AutoCAD's lineweights, in hundredths of a millimeter.
    internal static readonly int[] LineweightCodes =
        [0, 5, 9, 13, 15, 18, 20, 25, 30, 35, 40, 50, 53, 60, 70, 80, 90, 100, 106, 120, 140, 158, 200, 211];

    /// <summary>A layer's or an entity's color, as list_layers and get_entities give it.</summary>
    /// <param name="index">The AutoCAD Color Index (0 for ByBlock, 256 for ByLayer), or null for a true color.</param>
    /// <remarks>A color book's color is given by its red, green and blue, without the book's name.</remarks>
    public static string Color(int? index, byte red, byte green, byte blue) =>
        index switch
        {
            0 => "ByBlock",
            256 => "ByLayer",
            >= 1 and <= 7 => ColorNames[index.Value - 1],
            { } number => number.ToString(CultureInfo.InvariantCulture),
            null => string.Create(CultureInfo.InvariantCulture, $"{red},{green},{blue}"),
        };

    /// <summary>The opposite of <see cref="Color"/>, or null if the text isn't a color.</summary>
    /// <returns>The AutoCAD Color Index, or null with the red, green and blue of a true color.</returns>
    public static (short? Index, byte Red, byte Green, byte Blue)? ParseColor(string text)
    {
        var name = Array.FindIndex(ColorNames, name => name.Equals(text.Trim(), StringComparison.OrdinalIgnoreCase));
        if (name >= 0)
        {
            return ((short)(name + 1), 0, 0, 0);
        }

        if (short.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
        {
            return index is >= 1 and <= 255 ? (index, 0, 0, 0) : null;
        }

        var parts = text.Split(',');
        return parts.Length == 3
            && byte.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var red)
            && byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var green)
            && byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var blue)
                ? (null, red, green, blue)
                : null;
    }

    /// <summary>In millimeters, or null for Default.</summary>
    /// <param name="code">
    /// AutoCAD's LineWeight: hundredths of a millimeter, or negative for Default, ByLayer and ByBlock.
    /// </param>
    public static double? Lineweight(int code) => code < 0 ? null : code / 100.0;

    /// <summary>The opposite of <see cref="Lineweight"/>, or null if AutoCAD has no such lineweight.</summary>
    public static int? LineweightCode(double millimeters)
    {
        var code = Math.Round(millimeters * 100);
        return Math.Abs((millimeters * 100) - code) < 1e-6 && LineweightCodes.Contains((int)code) ? (int)code : null;
    }

    /// <summary>
    /// What is wrong with a manage_layers item on its own, or null. The checks that need the
    /// drawing are in the handler.
    /// </summary>
    public static string? Problem(LayerChange change) =>
        change switch
        {
            { Action: not LayerAction.Update, NewName: not null } => "newName is only for update.",
            { Action: LayerAction.Delete } when HasProperties(change) => "delete takes only a name.",
            { Action: LayerAction.Update, NewName: null } when !HasProperties(change) =>
                "update needs newName or a property to change.",
            { Color: { } color } when ParseColor(color) is null =>
                $"color must be red, yellow, green, cyan, blue, magenta, white, a number from 1 to 255, or \"r,g,b\" (got \"{color}\").",
            { Lineweight: { } lineweight } when LineweightCode(lineweight) is null => string.Create(
                CultureInfo.InvariantCulture,
                $"lineweight must be one of {string.Join(", ", LineweightCodes.Select(code => (code / 100.0).ToString(CultureInfo.InvariantCulture)))} (got {lineweight})."),
            _ => null,
        };

    private static bool HasProperties(LayerChange change) =>
        change is not { Color: null, Linetype: null, Lineweight: null, On: null, Frozen: null, Locked: null, Plottable: null };
}
