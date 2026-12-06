using System.Globalization;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Logic;

/// <summary>The parts of get_entities, create_entities and modify_entities that don't need AutoCAD.</summary>
internal static class EntityFormat
{
    /// <param name="code">AutoCAD's LineWeight: hundredths of a millimeter, or -1, -2 and -3.</param>
    public static string Lineweight(int code) =>
        code switch
        {
            -1 => "ByLayer",
            -2 => "ByBlock",
            -3 => "Default",
            _ => (code / 100.0).ToString(CultureInfo.InvariantCulture),
        };

    /// <summary>
    /// The first <see cref="EntityDetails.MaxContent"/> characters, never half of one, and the
    /// whole length if the text was cut.
    /// </summary>
    public static (string Content, int? Length) Cut(string text)
    {
        if (text.Length <= EntityDetails.MaxContent)
        {
            return (text, null);
        }

        var end = char.IsHighSurrogate(text[EntityDetails.MaxContent - 1]) ? EntityDetails.MaxContent - 1 : EntityDetails.MaxContent;
        return (text[..end], text.Length);
    }

    public static double Degrees(double radians) => radians * 180 / Math.PI;

    public static double Radians(double degrees) => degrees * Math.PI / 180;

    /// <summary>An entity's color, as create_entities takes it: like a layer's, or ByLayer or ByBlock.</summary>
    /// <returns>Like <see cref="LayerFormat.ParseColor"/>, with the index 256 for ByLayer and 0 for ByBlock.</returns>
    public static (short? Index, byte Red, byte Green, byte Blue)? ParseColor(string text) =>
        text.Trim() switch
        {
            var name when name.Equals("ByLayer", StringComparison.OrdinalIgnoreCase) => (256, 0, 0, 0),
            var name when name.Equals("ByBlock", StringComparison.OrdinalIgnoreCase) => (0, 0, 0, 0),
            _ => LayerFormat.ParseColor(text),
        };

    public static string WrongColor(string text) =>
        $"color must be ByLayer, ByBlock, red, yellow, green, cyan, blue, magenta, white, a number from 1 to 255, or \"r,g,b\" (got \"{text}\").";

    /// <summary>The opposite of <see cref="Lineweight"/>, or null if the text isn't a lineweight.</summary>
    public static int? LineweightCode(string text) =>
        text.Trim() switch
        {
            var name when name.Equals("ByLayer", StringComparison.OrdinalIgnoreCase) => -1,
            var name when name.Equals("ByBlock", StringComparison.OrdinalIgnoreCase) => -2,
            var name when name.Equals("Default", StringComparison.OrdinalIgnoreCase) => -3,
            var number => double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var millimeters)
                ? LayerFormat.LineweightCode(millimeters)
                : null,
        };

    public static string WrongLineweight(string text) =>
        $"lineweight must be ByLayer, ByBlock, Default, or one of {string.Join(", ", LayerFormat.LineweightCodes.Select(code => Lineweight(code)))} (got \"{text}\").";

    /// <summary>
    /// Plain text as MTEXT contents: backslashes and braces stay as they are, instead of starting
    /// formatting codes, and each line break starts a new paragraph.
    /// </summary>
    public static string MTextContents(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("{", "\\{", StringComparison.Ordinal)
            .Replace("}", "\\}", StringComparison.Ordinal)
            .Replace("\r\n", "\\P", StringComparison.Ordinal)
            .Replace("\n", "\\P", StringComparison.Ordinal)
            .Replace("\r", "\\P", StringComparison.Ordinal);
}
