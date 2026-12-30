using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

/// <summary>
/// Keeps what the app logs.
/// </summary>
public class LogCollector : ILoggerProvider
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

    public bool Contains(LogLevel level, string message) => _entries.Contains((level, message));

    public bool HasAtLeast(LogLevel level) => _entries.Any(entry => entry.Level >= level);

    public void Clear() => _entries.Clear();

    public override string ToString() => string.Join('\n', _entries);

    public ILogger CreateLogger(string categoryName) => new Logger(_entries);

    public void Dispose() => GC.SuppressFinalize(this);

    private class Logger(ConcurrentQueue<(LogLevel, string)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
