using System.Reflection;
using System.Runtime.Versioning;
using Xunit;

namespace AutocadMcp.Tests;

public class TestRuntimeTests
{
    [Fact]
    public void In_CI_each_target_runs_on_its_own_dotnet_version()
    {
        Assert.SkipWhen(
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")),
            "Local runs can use a newer .NET.");

        var target = typeof(TestRuntimeTests).Assembly.GetCustomAttribute<TargetFrameworkAttribute>();
        Assert.NotNull(target);
        Assert.Equal(new FrameworkName(target.FrameworkName).Version.Major, Environment.Version.Major);
    }
}
