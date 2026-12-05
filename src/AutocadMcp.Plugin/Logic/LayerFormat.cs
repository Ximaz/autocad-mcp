using System.Globalization;

namespace AutocadMcp.Plugin.Logic;

/// <summary>The parts of list_layers that don't need AutoCAD.</summary>
internal static class LayerFormat
{
    // AutoCAD's names for the colors 1 to 7, in English whatever AutoCAD's language.
    private static readonly string[] ColorNames = ["red", "yellow", "green", "cyan", "blue", "magenta", "white"];

    /// <summary>A layer's color, as list_layers gives it.</summary>
    /// <param name="index">The AutoCAD Color Index, or null for a true color.</param>
    /// <remarks>A color book's color is given by its red, green and blue, without the book's name.</remarks>
    public static string Color(int? index, byte red, byte green, byte blue) =>
        index switch
        {
            >= 1 and <= 7 => ColorNames[index.Value - 1],
            { } number => number.ToString(CultureInfo.InvariantCulture),
            null => string.Create(CultureInfo.InvariantCulture, $"{red},{green},{blue}"),
        };

    /// <summary>In millimeters, or null for Default.</summary>
    /// <param name="code">
    /// AutoCAD's LineWeight: hundredths of a millimeter, or negative for Default, ByLayer and ByBlock.
    /// </param>
    public static double? Lineweight(int code) => code < 0 ? null : code / 100.0;
}
