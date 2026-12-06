using System.Globalization;
using AutocadMcp.Protocol;
using AutocadMcp.Shared;

namespace AutocadMcp.Server;

/// <summary>
/// The server's settings (SRV-09). There is no config file: OpenCode passes these environment
/// variables in its MCP server entry (PKG-03). An empty variable is the same as an unset one.
/// </summary>
internal sealed record Settings
{
    /// <summary>
    /// AUTOCAD_MCP_PID: the only AutoCAD to use (PROTO-05). Only checked here: the pipe search
    /// reads it itself.
    /// </summary>
    public int? ProcessId { get; init; }

    /// <summary>AUTOCAD_MCP_TIMEOUT: a tool call's time limit (SRV-07).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>AUTOCAD_MCP_LOG_DIR.</summary>
    public string LogFolder { get; init; } = LogFile.DefaultFolder;

    /// <summary>
    /// AUTOCAD_MCP_AUDIT: "required" (true) refuses the write tools when the audit log can't be
    /// written, and "warn" (false) runs them with a warning (SRV-08).
    /// </summary>
    public bool AuditRequired { get; init; } = true;

    /// <summary>AUTOCAD_MCP_AUDIT_DIR (SRV-08). With DoNotVerify, like the log's folder.</summary>
    public string AuditFolder { get; init; } = Path.Combine(
        Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "autocad-mcp",
        "audit");

    /// <summary>AUTOCAD_MCP_AUDIT_DAYS: how long the audit log is kept (SRV-08).</summary>
    public int AuditDays { get; init; } = 90;

    /// <summary>AUTOCAD_MCP_READONLY: only the tools that read (SEC-02).</summary>
    public bool ReadOnly { get; init; }

    /// <summary>AUTOCAD_MCP_ALLOWED_DIRS: if any, the file tools only use paths inside them (SEC-03). In normal form.</summary>
    public IReadOnlyList<string> AllowedFolders { get; init; } = [];

    /// <exception cref="FormatException">A variable is invalid. The message names it.</exception>
    public static Settings Read(Func<string, string?> variables)
    {
        var settings = new Settings();
        if (Text(PipeNames.ProcessIdVariable) is { } processId)
        {
            settings = settings with
            {
                ProcessId = Number(processId, 1, int.MaxValue)
                    ?? throw Invalid(PipeNames.ProcessIdVariable, processId, "the process ID of the AutoCAD to use"),
            };
        }

        if (Text("AUTOCAD_MCP_TIMEOUT") is { } timeout)
        {
            settings = settings with
            {
                Timeout = TimeSpan.FromSeconds(Number(timeout, 1, 86_400)
                    ?? throw Invalid("AUTOCAD_MCP_TIMEOUT", timeout, "a whole number of seconds from 1 to 86400")),
            };
        }

        if (Text("AUTOCAD_MCP_LOG_DIR") is { } logFolder)
        {
            settings = settings with { LogFolder = Folder("AUTOCAD_MCP_LOG_DIR", logFolder) };
        }

        if (Text("AUTOCAD_MCP_AUDIT") is { } audit)
        {
            settings = settings with
            {
                AuditRequired = audit switch
                {
                    "required" => true,
                    "warn" => false,
                    _ => throw Invalid("AUTOCAD_MCP_AUDIT", audit, "required or warn"),
                },
            };
        }

        if (Text("AUTOCAD_MCP_AUDIT_DIR") is { } auditFolder)
        {
            settings = settings with { AuditFolder = Folder("AUTOCAD_MCP_AUDIT_DIR", auditFolder) };
        }

        if (Text("AUTOCAD_MCP_AUDIT_DAYS") is { } days)
        {
            settings = settings with
            {
                AuditDays = Number(days, 1, 36_500)
                    ?? throw Invalid("AUTOCAD_MCP_AUDIT_DAYS", days, "a whole number of days from 1 to 36500"),
            };
        }

        if (Text("AUTOCAD_MCP_READONLY") is { } readOnly)
        {
            settings = settings with
            {
                ReadOnly = readOnly switch
                {
                    "1" => true,
                    "0" => false,
                    _ => throw Invalid("AUTOCAD_MCP_READONLY", readOnly, "1 (on) or 0 (off)"),
                },
            };
        }

        if (Text("AUTOCAD_MCP_ALLOWED_DIRS") is { } allowed)
        {
            // A ";" at the end is easy to leave. The same format rules as the paths that tools take.
            var invalid = Invalid("AUTOCAD_MCP_ALLOWED_DIRS", allowed, "full folder paths separated by \";\"");
            var folders = allowed.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(folder => FilePaths.TryNormalize(folder, [], out var normal, out _) ? normal : throw invalid)
                .ToList();
            settings = settings with { AllowedFolders = folders.Count > 0 ? folders : throw invalid };
        }

        return settings;

        string? Text(string name) => variables(name) is { Length: > 0 } text ? text : null;
    }

    private static int? Number(string text, int min, int max) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max
            ? number
            : null;

    // A relative path would depend on the folder that the server starts in, like the user's project.
    private static string Folder(string name, string text) =>
        Path.IsPathFullyQualified(text) ? text : throw Invalid(name, text, "a full folder path");

    private static FormatException Invalid(string name, string text, string expected) =>
        new($"{name} is \"{text}\", but it must be {expected}.");
}
