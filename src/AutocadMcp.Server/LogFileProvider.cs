using AutocadMcp.Shared;
using Microsoft.Extensions.Logging;

namespace AutocadMcp.Server;

/// <summary>Writes .NET's log entries to a log file.</summary>
internal sealed class LogFileProvider(LogFile file) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(file, categoryName);

    public void Dispose()
    {
        // Each entry is written at once, so there is nothing to finish.
    }

    private sealed class Logger(LogFile file, string category) : ILogger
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
            file.Write(exception is null ? text : $"{text}{Environment.NewLine}{exception}");
        }
    }
}
