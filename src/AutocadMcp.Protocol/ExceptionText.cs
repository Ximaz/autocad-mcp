using System.Text;

namespace AutocadMcp.Protocol;

/// <summary>How the plugin and the server write exceptions to their logs.</summary>
public static class ExceptionText
{
    /// <summary>
    /// The type and stack trace of the exception and of each inner exception, but not their
    /// messages: these can contain a request's arguments or drawing content, like a layer name.
    /// Exception.ToString() contains them.
    /// </summary>
    /// <remarks>For an AggregateException, only its first inner exception.</remarks>
    public static string ForLog(Exception exception)
    {
        var text = new StringBuilder();
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e != exception)
            {
                text.Append(Environment.NewLine).Append(" ---> ");
            }

            text.Append(e.GetType());
            if (e.StackTrace is { } trace)
            {
                text.Append(Environment.NewLine).Append(trace);
            }
        }

        return text.ToString();
    }
}
