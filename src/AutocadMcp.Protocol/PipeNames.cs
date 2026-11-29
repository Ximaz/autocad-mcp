using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace AutocadMcp.Protocol;

[SupportedOSPlatform("windows")]
public static class PipeNames
{
    /// <summary>
    /// "autocad-mcp.(user SID).(process ID)". The SID keeps users apart on a shared computer,
    /// and the process ID keeps AutoCAD instances apart.
    /// </summary>
    public static string ForProcess(int processId)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return string.Create(CultureInfo.InvariantCulture, $"autocad-mcp.{identity.User}.{processId}");
    }
}
