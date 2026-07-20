using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using RuntimeLens.Abstractions;

namespace RuntimeLens.Collectors;

public sealed class RuntimeLensLoggerProvider : ILoggerProvider
{
    private readonly IRuntimeLens _engine;
    private readonly ConcurrentDictionary<string, RuntimeLensLogger> _loggers = new();

    public RuntimeLensLoggerProvider(IRuntimeLens engine)
    {
        _engine = engine;
    }

    public ILogger CreateLogger(string categoryName)
    {
        return _loggers.GetOrAdd(categoryName, name => new RuntimeLensLogger(name, _engine));
    }

    public void Dispose()
    {
        _loggers.Clear();
    }
}

public sealed class RuntimeLensLogger : ILogger
{
    private readonly string _categoryName;
    private readonly IRuntimeLens _engine;

    public RuntimeLensLogger(string categoryName, IRuntimeLens engine)
    {
        _categoryName = categoryName;
        _engine = engine;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel) || formatter is null) return;

        var message = $"[{logLevel}] [{_categoryName}] {formatter(state, exception)}";
        _engine.RecordLog(message);

        if (exception is not null)
        {
            _engine.TrackException(exception);
        }
    }
}
