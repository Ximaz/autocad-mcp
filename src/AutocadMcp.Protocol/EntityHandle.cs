using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace AutocadMcp.Protocol;

/// <summary>
/// Entities are named by their handle (PLG-05), like "1F3": it is stored in the drawing, so it
/// stays the same in every session. ObjectIds only last one session, so they never leave the
/// plugin. Results give handles as AutoCAD's Handle.ToString() writes them.
/// </summary>
public static class EntityHandle
{
    /// <summary>
    /// False if the text isn't a handle: 1 to 16 hexadecimal digits, without a prefix, a sign or
    /// spaces. Params types use it to refuse a bad handle before it reaches AutoCAD.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? text, out long value) =>
        long.TryParse(text is { Length: <= 16 } ? text : null, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);

    /// <summary>Why the text isn't a handle, or null if it is one.</summary>
    public static string? Problem(string? text) =>
        TryParse(text, out _) ? null : $"\"{text}\" isn't a handle. A handle has 1 to 16 hexadecimal digits, like 1F3.";
}
