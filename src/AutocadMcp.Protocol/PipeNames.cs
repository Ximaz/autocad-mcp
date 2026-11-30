using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace AutocadMcp.Protocol;

/// <summary>
/// The pipes are called "autocad-mcp.(user SID).(process ID)". The SID keeps users apart on a
/// shared computer, and the process ID keeps AutoCAD instances apart.
/// </summary>
public static class PipeNames
{
    /// <summary>If several AutoCAD instances are running, this variable has the process ID of the one to use.</summary>
    public const string ProcessIdVariable = "AUTOCAD_MCP_PID";

    [SupportedOSPlatform("windows")]
    public static string ForProcess(int processId) => Name(UserPrefix(), processId);

    /// <summary>Finds the current user's AutoCAD.</summary>
    /// <exception cref="ProtocolException">There is none, or the one to use isn't known.</exception>
    [SupportedOSPlatform("windows")]
    public static string Find() => Find(UserPrefix(), Environment.GetEnvironmentVariable(ProcessIdVariable));

    /// <summary>Like <see cref="Find()"/>, for pipe names that start with <paramref name="prefix"/>.</summary>
    [SupportedOSPlatform("windows")]
    public static string Find(string prefix, string? wantedProcessId) =>
        Choose(Directory.EnumerateFiles(@"\\.\pipe\").Select(path => Path.GetFileName(path)), prefix, wantedProcessId);

    /// <summary>The part of <see cref="Find()"/> that doesn't need Windows.</summary>
    public static string Choose(IEnumerable<string> pipeNames, string prefix, string? wantedProcessId)
    {
        ArgumentNullException.ThrowIfNull(pipeNames);
        ArgumentNullException.ThrowIfNull(prefix);

        // Any program can create a pipe with any name, and the errors below reach the model.
        // So only numbers are kept.
        var processIds = new List<int>();
        foreach (var name in pipeNames)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(name.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                processIds.Add(id);
            }
        }

        if (processIds.Count == 0)
        {
            throw new ProtocolException(
                ErrorCode.NotReady,
                "AutoCAD is not running, or the autocad-mcp plugin is not loaded. Start AutoCAD 2026 and try again.");
        }

        if (processIds.Count == 1)
        {
            return Name(prefix, processIds[0]);
        }

        if (int.TryParse(wantedProcessId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wanted)
            && processIds.Contains(wanted))
        {
            return Name(prefix, wanted);
        }

        processIds.Sort();
        var current = string.IsNullOrEmpty(wantedProcessId)
            ? "is not set"
            : $"is \"{wantedProcessId}\", which is not one of them";
        throw new ProtocolException(
            ErrorCode.NotReady,
            $"Several AutoCAD instances are running, with these process IDs: {string.Join(", ", processIds)}. "
            + $"{ProcessIdVariable} {current}. Set it to the one to use, or close the others.");
    }

    [SupportedOSPlatform("windows")]
    private static string UserPrefix()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $"autocad-mcp.{identity.User}.";
    }

    private static string Name(string prefix, int processId) =>
        string.Create(CultureInfo.InvariantCulture, $"{prefix}{processId}");
}
