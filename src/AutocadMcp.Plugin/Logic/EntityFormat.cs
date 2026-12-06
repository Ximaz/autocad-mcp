using System.Globalization;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Logic;

/// <summary>The parts of get_entities and create_entities that don't need AutoCAD.</summary>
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
