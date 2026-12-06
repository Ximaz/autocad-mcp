using AutocadMcp.Protocol;
using AutocadMcp.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

// SEC-03, the folder rules, with and without AUTOCAD_MCP_ALLOWED_DIRS. Z: is a mapped network drive.
public class FilePolicyTests
{
    private static readonly string[] Drawings = [FilePaths.Drawing];
    private static readonly string[] None = [];
    private static readonly string[] Allowed = [@"C:\Plans", @"\\server\share\Projets", @"Z:\Commun"];

    [Theory]
    [InlineData(@"C:\Plans\plan.dwg", @"C:\Plans\plan.dwg")]
    [InlineData(@"D:/Autre/plan.dwg", @"D:\Autre\plan.dwg")]
    public void Without_allowed_folders_any_local_path_is_used(string text, string expected) =>
        Assert.Equal(expected, FilePolicy.Check(text, Drawings, None, IsNetworkDrive));

    [Theory]
    [InlineData(@"\\server\share\plan.dwg", @"\\server\share\plan.dwg")]
    [InlineData(@"\\localhost\C$\Plans\plan.dwg", @"\\localhost\C$\Plans\plan.dwg")]
    [InlineData(@"z:\plan.dwg", @"Z:\plan.dwg")]
    public void Without_allowed_folders_no_network_path_is_used(string text, string path)
    {
        var error = Assert.Throws<ToolException>(() => FilePolicy.Check(text, Drawings, None, IsNetworkDrive));

        Assert.Equal(ToolErrors.ValidationFailed, error.Code);
        Assert.Equal(
            $"{path} is on a network share. This server only uses the shares that the user lists in AUTOCAD_MCP_ALLOWED_DIRS.",
            error.Message);
    }

    [Theory]
    [InlineData(@"C:\Plans\plan.dwg", @"C:\Plans\plan.dwg")]
    [InlineData(@"c:\PLANS\Étage 1\plan.dwg", @"C:\PLANS\Étage 1\plan.dwg")]
    [InlineData(@"C:\Plans\Old\..\plan.dwg", @"C:\Plans\plan.dwg")]
    [InlineData(@"\\server\share\Projets\A\plan.dwg", @"\\server\share\Projets\A\plan.dwg")]
    [InlineData(@"Z:\Commun\plan.dwg", @"Z:\Commun\plan.dwg")]
    public void With_allowed_folders_paths_inside_them_are_used_even_on_a_share(string text, string expected) =>
        Assert.Equal(expected, FilePolicy.Check(text, Drawings, Allowed, IsNetworkDrive));

    [Theory]
    [InlineData(@"D:\Autre\plan.dwg", @"D:\Autre\plan.dwg")]
    [InlineData(@"C:\Plans\..\Windows\plan.dwg", @"C:\Windows\plan.dwg")]
    [InlineData(@"C:\PlansX\plan.dwg", @"C:\PlansX\plan.dwg")]
    [InlineData(@"C:\plan.dwg", @"C:\plan.dwg")]
    [InlineData(@"\\server\share\plan.dwg", @"\\server\share\plan.dwg")]
    [InlineData(@"\\server\share\Projets2\plan.dwg", @"\\server\share\Projets2\plan.dwg")]
    [InlineData(@"\\other\share\Projets\plan.dwg", @"\\other\share\Projets\plan.dwg")]
    [InlineData(@"Z:\plan.dwg", @"Z:\plan.dwg")]
    public void With_allowed_folders_other_paths_are_refused(string text, string path)
    {
        var error = Assert.Throws<ToolException>(() => FilePolicy.Check(text, Drawings, Allowed, IsNetworkDrive));

        Assert.Equal(ToolErrors.ValidationFailed, error.Code);
        Assert.Equal(
            $@"{path} isn't in a folder that this server may use: C:\Plans, \\server\share\Projets, Z:\Commun.",
            error.Message);
    }

    [Fact]
    public void A_whole_drive_or_share_can_be_allowed()
    {
        string[] allowed = [@"D:\", @"\\server\share"];

        Assert.Equal(@"D:\A\plan.dwg", FilePolicy.Check(@"D:\A\plan.dwg", Drawings, allowed, IsNetworkDrive));
        Assert.Equal(@"\\SERVER\SHARE\plan.dwg", FilePolicy.Check(@"\\SERVER\SHARE\plan.dwg", Drawings, allowed, IsNetworkDrive));
        Assert.Throws<ToolException>(() => FilePolicy.Check(@"C:\A\plan.dwg", Drawings, allowed, IsNetworkDrive));
    }

    [Theory]
    [InlineData(@"..\plan.dwg")]
    [InlineData(@"\\?\C:\Plans\plan.dwg")]
    [InlineData(@"C:\Plans\NUL.dwg")]
    [InlineData(@"C:\Plans\plan.dxf")]
    public void The_format_rules_come_first(string text)
    {
        FilePaths.TryNormalize(text, Drawings, out _, out var problem);

        var error = Assert.Throws<ToolException>(() => FilePolicy.Check(text, Drawings, Allowed, IsNetworkDrive));

        Assert.Equal((ToolErrors.ValidationFailed, problem), (error.Code, error.Message));
    }

    private static bool IsNetworkDrive(string root) => root == @"Z:\";
}
