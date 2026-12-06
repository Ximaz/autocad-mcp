using AutocadMcp.Protocol;

namespace AutocadMcp.Server;

/// <summary>
/// SEC-03: after the format rules of <see cref="FilePaths"/>, the folder rules for the paths that
/// tools take. If AUTOCAD_MCP_ALLOWED_DIRS lists folders, only paths inside them. If not, any
/// local path, but no network path: \\server\share paths and mapped drives.
/// </summary>
/// <remarks>
/// ponytail: paths are read as text, so a link or junction inside an allowed folder can lead
/// elsewhere. Only the user can make one: the tools can't. Resolve links if that changes.
/// </remarks>
internal static class FilePolicy
{
    /// <summary>The path in its normal form, or a <see cref="ToolException"/> that says why tools can't use it.</summary>
    /// <param name="extensions">The file's possible extensions, like <see cref="FilePaths.Drawing"/>.</param>
    /// <param name="allowedFolders">From <see cref="Settings.AllowedFolders"/>.</param>
    /// <param name="isNetworkDrive">For the tests: says if a drive's root, like Z:\, is a mapped network drive.</param>
    public static string Check(
        string text, IReadOnlyList<string> extensions, IReadOnlyList<string> allowedFolders, Func<string, bool>? isNetworkDrive = null)
    {
        if (!FilePaths.TryNormalize(text, extensions, out var path, out var problem))
        {
            throw new ToolException(ToolErrors.ValidationFailed, problem);
        }

        if (allowedFolders.Any(folder => IsInside(path, folder)))
        {
            return path;
        }

        if (allowedFolders.Count > 0)
        {
            throw new ToolException(
                ToolErrors.ValidationFailed,
                $"{path} isn't in a folder that this server may use: {string.Join(", ", allowedFolders)}.");
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal) || (isNetworkDrive ?? IsNetworkDrive)(path[..3])
            ? throw new ToolException(
                ToolErrors.ValidationFailed,
                $"{path} is on a network share. This server only uses the shares that the user lists in AUTOCAD_MCP_ALLOWED_DIRS.")
            : path;
    }

    // Both in normal form. Windows ignores case in names.
    private static bool IsInside(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(folder.EndsWith('\\') ? folder : folder + @"\", StringComparison.OrdinalIgnoreCase);

    // The server only runs on Windows. Elsewhere, the tests give their own.
    private static bool IsNetworkDrive(string root) =>
        OperatingSystem.IsWindows() && new DriveInfo(root).DriveType == DriveType.Network;
}
