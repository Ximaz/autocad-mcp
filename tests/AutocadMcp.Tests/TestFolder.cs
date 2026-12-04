using Xunit;

namespace AutocadMcp.Tests;

/// <summary>The temporary folders where tests put files, like the server's log.</summary>
internal static class TestFolder
{
    /// <summary>
    /// Deletes the folder, unless the test failed: CI uploads the folders that are left (CI-01).
    /// A folder that is left gets the test's name, in test.txt.
    /// </summary>
    public static void Delete(string folder)
    {
        if (TestContext.Current.TestState?.Result == TestResult.Failed)
        {
            File.WriteAllText(Path.Combine(folder, "test.txt"), TestContext.Current.Test?.TestDisplayName);
            return;
        }

        Directory.Delete(folder, recursive: true);
    }
}
