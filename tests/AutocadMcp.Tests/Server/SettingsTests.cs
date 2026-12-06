using AutocadMcp.Server;
using AutocadMcp.Shared;
using Xunit;

namespace AutocadMcp.Tests.Server;

public class SettingsTests
{
    // Full on every system that runs the tests.
    private static readonly string Temp = Path.GetTempPath();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Unset_or_empty_variables_give_the_defaults(string? value)
    {
        var settings = Settings.Read(_ => value);

        Assert.Null(settings.ProcessId);
        Assert.Equal(TimeSpan.FromSeconds(120), settings.Timeout);
        Assert.Equal(LogFile.DefaultFolder, settings.LogFolder);
        Assert.True(settings.AuditRequired);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(LogFile.DefaultFolder)!, "audit"), settings.AuditFolder);
        Assert.Equal(90, settings.AuditDays);
        Assert.False(settings.ReadOnly);
        Assert.Empty(settings.AllowedFolders);
    }

    [Fact]
    public void Each_variable_is_read()
    {
        var variables = new Dictionary<string, string>
        {
            ["AUTOCAD_MCP_PID"] = "12345",
            ["AUTOCAD_MCP_TIMEOUT"] = "600",
            ["AUTOCAD_MCP_LOG_DIR"] = Temp + "logs",
            ["AUTOCAD_MCP_AUDIT"] = "warn",
            ["AUTOCAD_MCP_AUDIT_DIR"] = Temp + "audit",
            ["AUTOCAD_MCP_AUDIT_DAYS"] = "365",
            ["AUTOCAD_MCP_READONLY"] = "1",
            ["AUTOCAD_MCP_ALLOWED_DIRS"] = @"c:\Plans\;\\server\share\Modèles\Old\..;",
        };

        var settings = Settings.Read(variables.GetValueOrDefault);

        Assert.Equal(12345, settings.ProcessId);
        Assert.Equal(TimeSpan.FromSeconds(600), settings.Timeout);
        Assert.Equal(Temp + "logs", settings.LogFolder);
        Assert.False(settings.AuditRequired);
        Assert.Equal(Temp + "audit", settings.AuditFolder);
        Assert.Equal(365, settings.AuditDays);
        Assert.True(settings.ReadOnly);
        Assert.Equal([@"C:\Plans", @"\\server\share\Modèles"], settings.AllowedFolders);
    }

    [Theory]
    [InlineData("AUTOCAD_MCP_TIMEOUT", "1")]
    [InlineData("AUTOCAD_MCP_TIMEOUT", "86400")]
    [InlineData("AUTOCAD_MCP_AUDIT", "required")]
    [InlineData("AUTOCAD_MCP_AUDIT_DAYS", "1")]
    [InlineData("AUTOCAD_MCP_AUDIT_DAYS", "36500")]
    [InlineData("AUTOCAD_MCP_READONLY", "0")]
    public void The_limits_are_valid(string name, string value) =>
        Assert.Null(Record.Exception(() => Settings.Read(variable => variable == name ? value : null)));

    [Theory]
    [InlineData("AUTOCAD_MCP_PID", "abc", "the process ID of the AutoCAD to use")]
    [InlineData("AUTOCAD_MCP_PID", "0", "the process ID of the AutoCAD to use")]
    [InlineData("AUTOCAD_MCP_PID", "-12", "the process ID of the AutoCAD to use")]
    [InlineData("AUTOCAD_MCP_PID", " 12", "the process ID of the AutoCAD to use")]
    [InlineData("AUTOCAD_MCP_PID", "99999999999", "the process ID of the AutoCAD to use")]
    [InlineData("AUTOCAD_MCP_TIMEOUT", "0", "a whole number of seconds from 1 to 86400")]
    [InlineData("AUTOCAD_MCP_TIMEOUT", "86401", "a whole number of seconds from 1 to 86400")]
    [InlineData("AUTOCAD_MCP_TIMEOUT", "1.5", "a whole number of seconds from 1 to 86400")]
    [InlineData("AUTOCAD_MCP_TIMEOUT", "120s", "a whole number of seconds from 1 to 86400")]
    [InlineData("AUTOCAD_MCP_LOG_DIR", "logs", "a full folder path")]
    [InlineData("AUTOCAD_MCP_AUDIT", "Required", "required or warn")]
    [InlineData("AUTOCAD_MCP_AUDIT", "off", "required or warn")]
    [InlineData("AUTOCAD_MCP_AUDIT_DIR", @"..\audit", "a full folder path")]
    [InlineData("AUTOCAD_MCP_AUDIT_DAYS", "0", "a whole number of days from 1 to 36500")]
    [InlineData("AUTOCAD_MCP_AUDIT_DAYS", "36501", "a whole number of days from 1 to 36500")]
    [InlineData("AUTOCAD_MCP_READONLY", "true", "1 (on) or 0 (off)")]
    [InlineData("AUTOCAD_MCP_READONLY", "2", "1 (on) or 0 (off)")]
    [InlineData("AUTOCAD_MCP_ALLOWED_DIRS", "Plans", "full folder paths separated by \";\"")]
    [InlineData("AUTOCAD_MCP_ALLOWED_DIRS", ";", "full folder paths separated by \";\"")]
    [InlineData("AUTOCAD_MCP_ALLOWED_DIRS", @"\\?\C:\Plans", "full folder paths separated by \";\"")]
    [InlineData("AUTOCAD_MCP_ALLOWED_DIRS", @"C:\Plans\..\..", "full folder paths separated by \";\"")]
    public void An_invalid_value_is_refused_with_its_variables_name(string name, string value, string expected)
    {
        var error = Assert.Throws<FormatException>(() => Settings.Read(variable => variable == name ? value : null));

        Assert.Equal($"{name} is \"{value}\", but it must be {expected}.", error.Message);
    }

    [Fact]
    public void Every_folder_in_the_list_must_be_full()
    {
        var value = @"C:\Plans;Modèles";

        var error = Assert.Throws<FormatException>(
            () => Settings.Read(variable => variable == "AUTOCAD_MCP_ALLOWED_DIRS" ? value : null));

        Assert.StartsWith("AUTOCAD_MCP_ALLOWED_DIRS is", error.Message, StringComparison.Ordinal);
    }
}
