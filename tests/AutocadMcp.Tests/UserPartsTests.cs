using AutocadMcp.Protocol;
using AutocadMcp.Shared;
using Xunit;

namespace AutocadMcp.Tests;

// The real values. StatusReportTests and LogFileTests use their own.
public sealed class UserPartsTests
{
    [Fact]
    public void Current_hides_the_user_s_folder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Equal(Path.Combine("%USERPROFILE%", "plan.dwg"), UserParts.Current.Hide(Path.Combine(home, "plan.dwg")));
    }

    [Fact]
    public void Current_hides_the_user_s_sid_in_pipe_names()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows has user SIDs.");
            return;
        }

        Assert.Equal("autocad-mcp.<user SID>.1234", UserParts.Current.Hide(PipeNames.ForProcess(1234)));
    }
}
