using System.Globalization;
using Xunit;

namespace AutocadMcp.Tests;

public class TestCultureTests
{
    public static TheoryData<string> CultureAtDiscovery() => [CultureInfo.CurrentCulture.Name];

    [Theory]
    [MemberData(nameof(CultureAtDiscovery))]
    public void Every_thread_uses_the_requested_culture(string atDiscovery)
    {
        Assert.SkipWhen(string.IsNullOrEmpty(TestCulture.Name), "TEST_CULTURE is not set.");

        // UnsafeStart: this thread doesn't inherit the culture of the test.
        var (onNewThread, uiOnNewThread) = ("", "");
        var thread = new Thread(() => (onNewThread, uiOnNewThread) =
            (CultureInfo.CurrentCulture.Name, CultureInfo.CurrentUICulture.Name));
        thread.UnsafeStart();
        thread.Join();

        Assert.Equal(TestCulture.Name, atDiscovery);
        Assert.Equal(TestCulture.Name, CultureInfo.CurrentCulture.Name);
        Assert.Equal(TestCulture.Name, onNewThread);
        Assert.Equal(TestCulture.Name, uiOnNewThread);
    }
}
