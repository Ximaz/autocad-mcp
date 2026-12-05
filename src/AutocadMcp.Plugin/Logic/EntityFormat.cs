using System.Globalization;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Logic;

/// <summary>The parts of get_entities that don't need AutoCAD. Colors are in <see cref="LayerFormat"/>.</summary>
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
}
