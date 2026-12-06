using System.Diagnostics.CodeAnalysis;

namespace AutocadMcp.Protocol;

/// <summary>
/// The format rules of SEC-03 for the Windows paths that tools take. The server checks them first,
/// then the folder rules that need its settings (FilePolicy), and the plugin again before it opens
/// or writes a file. Paths are read as text, the same way on every system: the server never opens these files,
/// AutoCAD does.
/// </summary>
public static class FilePaths
{
    public const string Drawing = ".dwg";
    public const string Template = ".dwt";

    // The names that Windows keeps for devices, even with an extension, like NUL.dwg.
    private static readonly HashSet<string> Reserved = new(
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", .. Digits().SelectMany(digit => new[] { $"COM{digit}", $"LPT{digit}" })],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The path in its normal form: "\" between its parts, without "." and "..", and the drive
    /// letter in upper case. Or else why tools can't use it.
    /// </summary>
    /// <param name="text">A file's full path, like C:\Plans\plan.dwg, or a network one, like \\server\share\plan.dwg.</param>
    /// <param name="extensions">The file's possible extensions, or none for a folder.</param>
    public static bool TryNormalize(
        string text, IReadOnlyList<string> extensions, [NotNullWhen(true)] out string? path, [NotNullWhen(false)] out string? problem)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(extensions);
        path = null;
        var slashed = text.Replace('/', '\\');
        string root;
        string[] parts;
        if (slashed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // \\?\ and \\.\ go around Windows' own checks.
            parts = slashed[2..].Split('\\');
            if (parts[0] is "?" or ".")
            {
                problem = $"\"{text}\" is a device path. Give a full path, like C:\\Plans\\plan.dwg.";
                return false;
            }

            // A file needs a server, a share and a name: \\server\plan.dwg has no share.
            if (parts.Length < (extensions.Count > 0 ? 3 : 2) || parts[0].Length == 0 || parts[1].Length == 0)
            {
                problem = $"\"{text}\" isn't a full network path, like \\\\server\\share\\plan.dwg.";
                return false;
            }

            if ((NameProblem(parts[0]) ?? NameProblem(parts[1])) is { } nameProblem)
            {
                problem = nameProblem;
                return false;
            }

            root = $@"\\{parts[0]}\{parts[1]}";
            parts = parts[2..];
        }
        else if (slashed is [var letter, ':', '\\', ..] && char.IsAsciiLetter(letter))
        {
            root = $"{char.ToUpperInvariant(letter)}:";
            parts = slashed[3..].Split('\\');
        }
        else
        {
            problem = $"\"{text}\" isn't a full path. Give one like C:\\Plans\\plan.dwg.";
            return false;
        }

        List<string> kept = [];
        foreach (var part in parts)
        {
            if (part is "" or ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (kept.Count == 0)
                {
                    problem = $"\"{text}\" goes above {root}\\ with \"..\".";
                    return false;
                }

                kept.RemoveAt(kept.Count - 1);
                continue;
            }

            if (NameProblem(part) is { } nameProblem)
            {
                problem = nameProblem;
                return false;
            }

            kept.Add(part);
        }

        if (extensions.Count > 0
            && (kept.Count == 0 || !extensions.Any(extension => kept[^1].Length > extension.Length && kept[^1].EndsWith(extension, StringComparison.OrdinalIgnoreCase))))
        {
            problem = $"\"{text}\" must be a file ending with {string.Join(" or ", extensions)}.";
            return false;
        }

        // A drive's root keeps its "\": C: alone is the drive's current folder.
        path = kept.Count > 0 ? $@"{root}\{string.Join('\\', kept)}" : root.EndsWith(':') ? root + @"\" : root;
        problem = null;
        return true;
    }

    private static string? NameProblem(string name)
    {
        if (name.Any(character => character < ' ' || "<>:\"|?*".Contains(character, StringComparison.Ordinal)))
        {
            return $"\"{name}\" has a character that Windows refuses in names: < > : \" | ? * or a control character.";
        }

        // Windows drops them, so the name would be another one.
        if (name.EndsWith('.') || name.EndsWith(' '))
        {
            return $"\"{name}\" ends with a dot or a space, which Windows drops.";
        }

        return Reserved.Contains(name.Split('.')[0].TrimEnd(' '))
            ? $"\"{name}\" is a name that Windows keeps for a device."
            : null;
    }

    // 0 to 9, then ¹, ² and ³, which Windows also reads as digits of COM and LPT.
    private static char[] Digits() => [.. "0123456789", (char)0xB9, (char)0xB2, (char)0xB3];
}
