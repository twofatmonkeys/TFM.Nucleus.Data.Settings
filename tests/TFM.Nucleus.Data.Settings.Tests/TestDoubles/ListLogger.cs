using Microsoft.Extensions.Logging;

namespace TFM.Nucleus.Data.Settings.Tests.TestDoubles;

/// <summary>One captured log entry, with the message already formatted.</summary>
internal sealed record LogRecord(LogLevel Level, string Message, Exception? Exception);

/// <summary>
/// Captures log entries so a test can assert on what the package reported.
/// </summary>
/// <remarks>
/// Hand written rather than mocked: the assertions here are about which level was used and what
/// the message named, and a real logger states that far more plainly than mock setup does.
/// </remarks>
internal sealed class ListLogger<T> : ILogger<T>
{
    public List<LogRecord> Records { get; } = [];

    public IEnumerable<LogRecord> OfLevel(LogLevel level) => Records.Where(record => record.Level == level);

    IDisposable? ILogger.BeginScope<TState>(TState state) => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Records.Add(new LogRecord(logLevel, formatter(state, exception), exception));
    }
}
