using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens.Collectors;

/// <summary>
/// Structured ILoggerProvider forwarding application logs into RuntimeLens with automatic
/// trace correlation, dashboard self-noise exclusion, structured property extraction, and sensitive data masking.
/// </summary>
public sealed class RuntimeLensLoggerProvider : ILoggerProvider
{
    private readonly IRuntimeLens _engine;
    private readonly ConcurrentDictionary<string, RuntimeLensLogger> _loggers = new(StringComparer.OrdinalIgnoreCase);

    public RuntimeLensLoggerProvider(IRuntimeLens engine)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    }

    public ILogger CreateLogger(string categoryName)
    {
        return _loggers.GetOrAdd(categoryName ?? string.Empty, name => new RuntimeLensLogger(name, _engine));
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
        _categoryName = categoryName ?? string.Empty;
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) =>
        logLevel != LogLevel.None &&
        (_engine is not RuntimeLensEngine core || (core.Options.EnableLogging && MapSeverity(logLevel) >= core.Options.MinimumLogSeverity)) &&
        !RuntimeLensActivityContext.IsLoggingSuppressed &&
        !_categoryName.StartsWith("RuntimeLens.", StringComparison.OrdinalIgnoreCase);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel) || formatter is null) return;

        try
        {
            var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? requestPath = null;

            if (state is IEnumerable<KeyValuePair<string, object?>> structuredState)
            {
                foreach (var kv in structuredState)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Key == "{OriginalFormat}") continue;
                    var valStr = kv.Value?.ToString() ?? string.Empty;
                    properties[kv.Key] = valStr;
                    if (kv.Key.Equals("Path", StringComparison.OrdinalIgnoreCase))
                    {
                        requestPath = valStr;
                    }
                }
            }

            var coreEngine = _engine as RuntimeLensEngine;
            var filters = coreEngine?.Options.Filters;
            var message = formatter(state, exception);

            // Exclude ASP.NET Core hosting/routing logs emitted for internal dashboard polling or ignored/noise paths
            // (prevents Log Explorer pollution with orphan TraceIds that intentionally have no stored TraceSnapshot).
            if (ShouldExcludeLog(filters, requestPath, message))
            {
                return;
            }

            var activeScope = coreEngine?.CurrentScope;
            var activity = Activity.Current;
            var traceId = !string.IsNullOrEmpty(activeScope?.TraceId)
                ? activeScope!.TraceId
                : (activity != null && activity.IdFormat == ActivityIdFormat.W3C ? ActivityMarkers.GetTraceId(activity) : string.Empty);
            var spanId = !string.IsNullOrEmpty(activeScope?.SpanId)
                ? activeScope!.SpanId
                : (activity != null && activity.IdFormat == ActivityIdFormat.W3C ? ActivityMarkers.GetSpanId(activity) : string.Empty);

            var record = new LogRecord
            {
                TimestampUtc = DateTime.UtcNow,
                Severity = MapSeverity(logLevel),
                Category = _categoryName,
                EventId = eventId.Id,
                Message = message,
                TraceId = traceId,
                SpanId = spanId,
                Exception = exception != null ? DiagnosticExceptionInfo.FromException(exception) : null,
                Properties = properties
            };

            _engine.RecordLog(record);

            // Handled exceptions logged as warnings must not turn a successful request into a failed one.
            if (exception is not null && logLevel >= LogLevel.Error)
            {
                _engine.TrackException(exception);
            }
        }
        catch
        {
            // Never let logging telemetry throw back into host application
        }
    }

    private bool ShouldExcludeLog(FilterOptions? filters, string? requestPath, string message)
    {
        if (filters is null) return false;

        if (!string.IsNullOrEmpty(requestPath))
        {
            if (!filters.TrackDashboardRequests &&
                !string.IsNullOrEmpty(filters.DashboardRoutePrefix) &&
                RuntimeHelper.MatchesPathPrefix(requestPath!, filters.DashboardRoutePrefix))
            {
                return true;
            }

            if (NoiseFilter.IsNoisePath(requestPath!))
                return true;

            foreach (var ignored in filters.IgnoredPaths)
            {
                if (RuntimeHelper.MatchesPathPrefix(requestPath!, ignored))
                    return true;
            }
        }

        // Fallback for ASP.NET Core Hosting Diagnostics logs whose structured Path may be embedded in the URL string
        if (!filters.TrackDashboardRequests &&
            !string.IsNullOrEmpty(filters.DashboardRoutePrefix) &&
            _categoryName.StartsWith("Microsoft.AspNetCore.", StringComparison.OrdinalIgnoreCase) &&
            message.IndexOf(filters.DashboardRoutePrefix, StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return true;
        }

        return false;
    }

    private static LogSeverity MapSeverity(LogLevel level) => level switch
    {
        LogLevel.Trace => LogSeverity.Trace,
        LogLevel.Debug => LogSeverity.Debug,
        LogLevel.Information => LogSeverity.Information,
        LogLevel.Warning => LogSeverity.Warning,
        LogLevel.Error => LogSeverity.Error,
        LogLevel.Critical => LogSeverity.Critical,
        _ => LogSeverity.Information
    };
}
