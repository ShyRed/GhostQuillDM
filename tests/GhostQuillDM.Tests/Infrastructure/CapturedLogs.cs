using Microsoft.Extensions.Logging;

namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>A logger provider that keeps every formatted message, to check what reaches the application log (and what must not).</summary>
public sealed class CapturedLogs : ILoggerProvider
{
    private readonly Lock _lock = new();
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    public IReadOnlyList<string> Messages => MessagesFrom(LogLevel.Trace);

    /// <summary>The messages logged as a warning or worse.</summary>
    public IReadOnlyList<string> Warnings => MessagesFrom(LogLevel.Warning);

    private List<string> MessagesFrom(LogLevel least)
    {
        lock (_lock)
        {
            return [.. _entries.Where(e => e.Level >= least).Select(e => e.Message)];
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
        // Nothing to release.
    }

    private void Add(LogLevel level, string message)
    {
        lock (_lock)
        {
            _entries.Add((level, message));
        }
    }

    private sealed class Logger(CapturedLogs logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Add(logLevel, formatter(state, exception));
    }
}
