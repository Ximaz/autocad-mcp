using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

public sealed class ExceptionTextTests
{
    /// <summary>In the messages of <see cref="Throw{T}"/>'s exceptions.</summary>
    internal const string Secret = "SECRET";

    /// <summary>
    /// Throws an InvalidOperationException with a FormatException inside. Both were thrown, so
    /// both have a stack trace, and both have <see cref="Secret"/> as their message.
    /// </summary>
    internal static T Throw<T>()
    {
        try
        {
            return Inner<T>();
        }
        catch (FormatException e)
        {
            throw new InvalidOperationException(Secret, e);
        }
    }

    /// <summary>Checks the log text of <see cref="Throw{T}"/>'s exception.</summary>
    internal static void AssertLogged(string text)
    {
        Assert.Contains("System.InvalidOperationException" + Environment.NewLine + "   at ", text, StringComparison.Ordinal);
        Assert.Contains(" ---> System.FormatException" + Environment.NewLine + "   at ", text, StringComparison.Ordinal);
        Assert.Contains($"{nameof(ExceptionTextTests)}.{nameof(Inner)}", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_text_has_each_type_and_stack_trace_but_no_message()
    {
        var text = ExceptionText.ForLog(Assert.Throws<InvalidOperationException>(Throw<object>));

        Assert.StartsWith("System.InvalidOperationException" + Environment.NewLine, text, StringComparison.Ordinal);
        AssertLogged(text);
    }

    [Fact]
    public void An_exception_that_was_never_thrown_has_no_stack_trace() =>
        Assert.Equal(
            "System.InvalidOperationException" + Environment.NewLine + " ---> System.FormatException",
            ExceptionText.ForLog(new InvalidOperationException(Secret, new FormatException(Secret))));

    private static T Inner<T>() => throw new FormatException(Secret);
}
