using AutocadMcp.Protocol;
using Microsoft.Extensions.Logging;

namespace AutocadMcp.Server;

/// <summary>Writes .NET's log entries as text, without the messages of their exceptions.</summary>
/// <param name="write">Gets each entry. Several threads can call it at once.</param>
internal sealed class LogProvider(Action<string> write) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(write, categoryName);

    public void Dispose()
    {
        // Each entry is written at once, so there is nothing to finish.
    }

    private sealed class Logger(Action<string> write, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        // .NET has already checked the minimum level.
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var text = $"{logLevel} {category}: {formatter(state, exception)}";
            write(exception is null ? text : $"{text}{Environment.NewLine}{ExceptionText.ForLog(exception)}");
        }
    }
}
