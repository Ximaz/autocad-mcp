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
    /// <summary>
    /// If this variable is set, only the AutoCAD with this process ID is used. It must be set
    /// if several are running.
    /// </summary>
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

        processIds.Sort();
        var found = string.Join(", ", processIds);
        if (string.IsNullOrEmpty(wantedProcessId))
        {
            return processIds.Count == 1
                ? Name(prefix, processIds[0])
                : throw new ProtocolException(
                    ErrorCode.NotReady,
                    $"Several AutoCAD instances are running, with these process IDs: {found}. "
                    + $"Set {ProcessIdVariable} to the one to use, or close the others.");
        }

        // Never another one, even if it is the only one: the next change would go to the wrong AutoCAD.
        return int.TryParse(wantedProcessId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wanted)
            && processIds.Contains(wanted)
            ? Name(prefix, wanted)
            : throw new ProtocolException(
                ErrorCode.NotReady,
                $"{ProcessIdVariable} is \"{wantedProcessId}\", but AutoCAD is running with these process IDs: {found}. "
                + "The ID changes each time AutoCAD starts. "
                + "Set the variable to the one to use, or remove it if only one is running.");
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
