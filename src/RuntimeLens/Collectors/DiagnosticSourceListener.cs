using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens.Collectors;

/// <summary>
/// Subscribes to DiagnosticListener sources to capture outgoing HTTP, SQL, EF Core, and Redis telemetry
/// with accurate Start/Stop duration correlation, sensitive data masking, and duplicate suppression.
/// </summary>
public sealed class DiagnosticSourceListener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly IRuntimeLens _engine;
    private readonly RuntimeLensOptions _options;
    private readonly List<IDisposable> _subscriptions = new();
    private readonly object _subLock = new();
    private readonly ConcurrentDictionary<int, InFlightState> _inFlight = new();
    private bool _disposed;

    private readonly struct InFlightState
    {
        public long StartTimestamp { get; }
        public DateTime StartUtc { get; }

        public InFlightState(long startTimestamp, DateTime startUtc)
        {
            StartTimestamp = startTimestamp;
            StartUtc = startUtc;
        }
    }

    public DiagnosticSourceListener(IRuntimeLens engine, IOptions<RuntimeLensOptions>? options = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options?.Value ?? new RuntimeLensOptions();
    }

    public void Subscribe()
    {
        lock (_subLock)
        {
            if (_disposed) return;
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }
    }

    public void OnNext(DiagnosticListener value)
    {
        if (value is null) return;

        bool shouldSubscribe =
            (_options.EnableHttpTracking && value.Name == "HttpHandlerDiagnosticListener") ||
            (_options.EnableSqlTracking && value.Name is "SqlClientDiagnosticListener" or "Microsoft.Data.SqlClient" or "Microsoft.EntityFrameworkCore") ||
            (_options.EnableRedisTracking && value.Name == "StackExchange.Redis");

        if (shouldSubscribe)
        {
            lock (_subLock)
            {
                if (_disposed) return;
                _subscriptions.Add(value.Subscribe(this));
            }
        }
    }

    public void OnNext(KeyValuePair<string, object?> pair)
    {
        if (_disposed || !_options.EnableTracing) return;

        try
        {
            var key = pair.Key;
            var value = pair.Value;
            if (value is null) return;

            // 1. Outgoing HTTP Client Requests (Start / Stop / Exception)
            if (_options.EnableHttpTracking && !RuntimeLensActivityContext.IsHttpSuppressed)
            {
                if (key.EndsWith("HttpRequestOut.Start", StringComparison.Ordinal))
                {
                    var req = GetProperty<object>(value, "Request");
                    if (req != null) TrackStart(RuntimeHelpers.GetHashCode(req));
                    return;
                }

                if (key.EndsWith("HttpRequestOut.Stop", StringComparison.Ordinal))
                {
                    HandleHttpOutStop(value);
                    return;
                }
            }

            // 2. SQL Client / EF Core Database Commands (Before / After / Error)
            if (_options.EnableSqlTracking && !RuntimeLensActivityContext.IsSqlSuppressed)
            {
                if (key.EndsWith("WriteCommandBefore", StringComparison.Ordinal) ||
                    key.EndsWith(".CommandBefore", StringComparison.OrdinalIgnoreCase) ||
                    key == "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting")
                {
                    var cmd = GetProperty<object>(value, "Command");
                    if (cmd != null) TrackStart(RuntimeHelpers.GetHashCode(cmd));
                    return;
                }

                if (key.EndsWith("WriteCommandAfter", StringComparison.Ordinal) ||
                    key.EndsWith(".CommandAfter", StringComparison.OrdinalIgnoreCase) ||
                    key == "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted")
                {
                    HandleSqlCompleted(value, isError: false);
                    return;
                }

                if (key.EndsWith("WriteCommandError", StringComparison.Ordinal) ||
                    key.EndsWith(".CommandError", StringComparison.OrdinalIgnoreCase) ||
                    key == "Microsoft.EntityFrameworkCore.Database.Command.CommandError")
                {
                    HandleSqlCompleted(value, isError: true);
                    return;
                }
            }

            // 3. StackExchange.Redis Diagnostic Events
            if (_options.EnableRedisTracking && !RuntimeLensActivityContext.IsRedisSuppressed &&
                key.StartsWith("StackExchange.Redis", StringComparison.OrdinalIgnoreCase))
            {
                HandleRedisEvent(value);
            }
        }
        catch
        {
            // Isolate listener errors completely
        }
    }

    private void HandleHttpOutStop(object payload)
    {
        var request = GetProperty<object>(payload, "Request");
        if (request is null) return;

        var url = GetProperty<object>(request, "RequestUri")?.ToString() ?? string.Empty;
        if (IsIgnoredUrl(url))
        {
            _inFlight.TryRemove(RuntimeHelpers.GetHashCode(request), out _);
            return;
        }

        var response = GetProperty<object>(payload, "Response");
        var method = GetProperty<object>(request, "Method")?.ToString() ?? "GET";
        var statusCode = response != null ? ConvertToInt(GetProperty<object>(response, "StatusCode"), 200) : 0;
        var taskStatus = GetProperty<object>(payload, "RequestTaskStatus")?.ToString() ?? string.Empty;
        var isFaulted = taskStatus.Equals("Faulted", StringComparison.OrdinalIgnoreCase);
        var isCanceled = taskStatus.Equals("Canceled", StringComparison.OrdinalIgnoreCase);

        var (durationMs, startUtc) = CompleteStart(RuntimeHelpers.GetHashCode(request));
        string host = string.Empty;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            host = uri.Authority;
        }

        var coreEngine = _engine as RuntimeLensEngine;
        var safeUrl = coreEngine != null ? coreEngine.Masker.MaskUrl(url) : url;
        var opName = string.IsNullOrEmpty(host) ? $"HTTP {method} {safeUrl}" : $"HTTP {method} {host}{uri?.AbsolutePath}";

        using var scope = coreEngine != null
            ? coreEngine.StartInternalScope(opName, "HTTP", startUtc)
            : _engine.StartScope(opName, "HTTP");

        scope.AddTag("http.client.method", method);
        scope.AddTag("http.client.host", host);
        scope.AddTag("http.client.url", safeUrl);
        scope.AddTag("http.client.status_code", statusCode.ToString());
        scope.AddTag("dependency.type", "HTTP");

        if (scope is RuntimeLensScope rlScope)
        {
            rlScope.SetExplicitDuration(durationMs);
            rlScope.SetHttpDetails(new HttpDiagnosticInfo
            {
                Method = method,
                Url = safeUrl,
                Host = host,
                StatusCode = statusCode,
                DurationMs = durationMs,
                IsOutgoing = true,
                IsTimeout = isCanceled,
                ErrorMessage = isFaulted ? "Outgoing HTTP request faulted." : (isCanceled ? "Outgoing HTTP request timed out or canceled." : string.Empty)
            });

            if (isFaulted || isCanceled)
            {
                rlScope.Snapshot.Exception ??= new DiagnosticExceptionInfo
                {
                    Type = isCanceled ? nameof(TimeoutException) : "HttpRequestException",
                    Message = isCanceled ? $"Outgoing HTTP {method} to {host} timed out/canceled." : $"Outgoing HTTP {method} to {host} failed."
                };
            }
        }

        _engine.Metrics.Counter("http.client.requests", "count").Increment();
        _engine.Metrics.Histogram("http.client.duration", "ms").Record(durationMs);
    }

    private void HandleSqlCompleted(object payload, bool isError)
    {
        var command = GetProperty<object>(payload, "Command");
        if (command is null) return;

        var commandText = GetProperty<string>(command, "CommandText") ?? "SQL Command";
        var commandType = GetProperty<object>(command, "CommandType")?.ToString() ?? "Text";
        var connection = GetProperty<object>(command, "Connection");
        var database = GetProperty<string>(command, "Database")
            ?? (connection != null ? GetProperty<string>(connection, "Database") : null)
            ?? string.Empty;
        var dataSource = connection != null ? GetProperty<string>(connection, "DataSource") ?? string.Empty : string.Empty;
        var exception = isError ? GetProperty<Exception>(payload, "Exception") : null;

        var (durationMs, startUtc) = CompleteStart(RuntimeHelpers.GetHashCode(command));
        var payloadDuration = GetProperty<TimeSpan>(payload, "Duration");
        if (payloadDuration > TimeSpan.Zero)
        {
            durationMs = payloadDuration.TotalMilliseconds;
        }

        var coreEngine = _engine as RuntimeLensEngine;
        var maskedSql = coreEngine != null ? coreEngine.Masker.MaskSql(commandText) : commandText;
        var dbLabel = string.IsNullOrWhiteSpace(database) ? "SQL" : database;

        using var scope = coreEngine != null
            ? coreEngine.StartInternalScope($"SQL {dbLabel}", "SQL", startUtc)
            : _engine.StartScope($"SQL {dbLabel}", "SQL");

        scope.AddTag("db.statement", maskedSql);
        scope.AddTag("dependency.type", "SQL");
        if (!string.IsNullOrEmpty(database)) scope.AddTag("db.name", database);
        if (!string.IsNullOrEmpty(dataSource)) scope.AddTag("db.system", dataSource);

        if (exception != null)
        {
            scope.TrackException(exception);
        }

        if (scope is RuntimeLensScope rlScope)
        {
            rlScope.SetExplicitDuration(durationMs);
            rlScope.SetSqlDetails(new SqlDiagnosticInfo
            {
                CommandText = maskedSql,
                CommandType = commandType,
                Database = database,
                DataSource = dataSource,
                Provider = command.GetType().Namespace ?? "SqlClient",
                DurationMs = durationMs,
                IsSuccess = !isError && exception is null,
                ErrorMessage = exception?.Message ?? string.Empty
            });
        }

        _engine.Metrics.Counter("db.client.queries", "count").Increment();
        _engine.Metrics.Histogram("db.client.duration", "ms").Record(durationMs);
    }

    private void HandleRedisEvent(object payload)
    {
        var command = GetProperty<string>(payload, "Command") ?? "REDIS";
        var key = GetProperty<string>(payload, "Key") ?? string.Empty;
        var endpoint = GetProperty<string>(payload, "EndPoint") ?? string.Empty;
        var elapsed = GetProperty<TimeSpan>(payload, "ElapsedTime");
        var durationMs = elapsed > TimeSpan.Zero ? elapsed.TotalMilliseconds : (Activity.Current?.Duration.TotalMilliseconds ?? 0.0);
        var exception = GetProperty<Exception>(payload, "Exception");

        var coreEngine = _engine as RuntimeLensEngine;
        using var scope = coreEngine != null
            ? coreEngine.StartInternalScope($"REDIS {command}", "REDIS")
            : _engine.StartScope($"REDIS {command}", "REDIS");

        scope.AddTag("redis.command", command);
        scope.AddTag("dependency.type", "REDIS");
        if (!string.IsNullOrEmpty(key)) scope.AddTag("redis.key", key);
        if (exception != null) scope.TrackException(exception);

        if (scope is RuntimeLensScope rlScope)
        {
            if (durationMs > 0) rlScope.SetExplicitDuration(durationMs);
            rlScope.SetRedisDetails(new RedisDiagnosticInfo
            {
                Command = command,
                Key = key,
                Endpoint = endpoint,
                DurationMs = durationMs,
                IsSuccess = exception is null,
                IsTimeout = exception is TimeoutException,
                ErrorMessage = exception?.Message ?? string.Empty
            });
        }

        _engine.Metrics.Counter("redis.client.commands", "count").Increment();
        _engine.Metrics.Histogram("redis.client.duration", "ms").Record(durationMs);
    }

    private void TrackStart(int hashKey)
    {
        // Cap in-flight dictionary size defensively to prevent unbounded leaks on orphaned Start events
        if (_inFlight.Count > 4096)
        {
            _inFlight.Clear();
        }
        _inFlight[hashKey] = new InFlightState(RuntimeHelper.GetTimestamp(), DateTime.UtcNow);
    }

    private (double DurationMs, DateTime StartUtc) CompleteStart(int hashKey)
    {
        if (_inFlight.TryRemove(hashKey, out var state))
        {
            return (RuntimeHelper.GetElapsedMilliseconds(state.StartTimestamp), state.StartUtc);
        }

        var activity = Activity.Current;
        if (activity != null && activity.Duration > TimeSpan.Zero)
        {
            return (activity.Duration.TotalMilliseconds, activity.StartTimeUtc);
        }

        return (0.0, DateTime.UtcNow);
    }

    private bool IsIgnoredUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return true;
        if (NoiseFilter.IsNoisePath(url)) return true;

        var path = url;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            path = uri.AbsolutePath;
        }

        if (!_options.Filters.TrackDashboardRequests &&
            RuntimeHelper.MatchesPathPrefix(path, _options.Filters.DashboardRoutePrefix))
        {
            return true;
        }

        foreach (var ignored in _options.Filters.IgnoredPaths)
        {
            if (RuntimeHelper.MatchesPathPrefix(path, ignored) || RuntimeHelper.ContainsIgnoreCase(url, ignored))
                return true;
        }

        return false;
    }

    private static int ConvertToInt(object? val, int fallback)
    {
        if (val is null) return fallback;
        if (val is int i) return i;
        try { return Convert.ToInt32(val); } catch { return fallback; }
    }

#if NET6_0_OR_GREATER
    [UnconditionalSuppressMessage("Trimming", "IL2075:ReflectionToHeader", Justification = "DiagnosticListener payload inspection requires dynamic property access.")]
#endif
    private static T? GetProperty<T>(object target, string propertyName)
    {
        if (target is null) return default;
        var prop = target.GetType().GetProperty(propertyName);
        if (prop != null)
        {
            var val = prop.GetValue(target);
            if (val is T typedVal) return typedVal;
            if (val != null)
            {
                try { return (T)Convert.ChangeType(val, typeof(T)); } catch { }
            }
        }
        return default;
    }

    public void OnCompleted() { }
    public void OnError(Exception error) { }

    public void Dispose()
    {
        lock (_subLock)
        {
            if (_disposed) return;
            _disposed = true;

            foreach (var sub in _subscriptions)
            {
                try { sub.Dispose(); } catch { }
            }
            _subscriptions.Clear();
            _inFlight.Clear();
        }
    }
}
