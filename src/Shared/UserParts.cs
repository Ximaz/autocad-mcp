using System.Runtime.Versioning;
using System.Security.Principal;

namespace AutocadMcp.Shared;

/// <summary>
/// Text that identifies the user, and what shows instead, so that the logs and MCPSTATUS can be
/// pasted in a public issue (PLG-06). Replaced in the given order, ignoring case. Empty parts are
/// skipped.
/// </summary>
internal sealed class UserParts(params (string Part, string Shown)[] parts)
{
    /// <summary>
    /// The current user's SID, which pipe names contain, then the folders with the user's name.
    /// The SID only exists on Windows.
    /// </summary>
    public static UserParts Current { get; } = new(
        (OperatingSystem.IsWindows() ? Sid() : "", "<user SID>"),
        (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%"),
        (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%"));

    public string Hide(string text)
    {
        foreach (var (part, shown) in parts)
        {
            if (part.Length > 0)
            {
                text = text.Replace(part, shown, StringComparison.OrdinalIgnoreCase);
            }
        }

        return text;
    }

    [SupportedOSPlatform("windows")]
    private static string Sid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? "";
    }
}
