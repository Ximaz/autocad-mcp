using System.Globalization;
using System.Runtime.CompilerServices;

namespace AutocadMcp.Tests;

/// <summary>Runs every test in the culture named by TEST_CULTURE, like fr-FR (if set).</summary>
internal static class TestCulture
{
    internal static string? Name { get; } = Environment.GetEnvironmentVariable("TEST_CULTURE");

    // Not an xUnit fixture: that runs after test discovery, too late for theory data.
    // Not xUnit's culture option: it misses threads that don't inherit the test's culture.
    [ModuleInitializer]
    internal static void Apply()
    {
        if (string.IsNullOrEmpty(Name))
        {
            return;
        }

        // A typo can't silently test the wrong culture: an unknown name throws, so no test
        // runs. xUnit then only reports that the test process "did not return valid JSON".
        var culture = CultureInfo.GetCultureInfo(Name, predefinedOnly: true);
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }
}
