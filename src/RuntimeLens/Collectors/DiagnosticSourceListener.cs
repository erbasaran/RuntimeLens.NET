using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens.Collectors;

/// <summary>
/// Automatic instrumentation for outbound HTTP calls, SQL Server and EF Core commands, and every client library that publishes
/// activities (PostgreSQL, MySQL, Oracle, MongoDB, Elasticsearch, RabbitMQ, Kafka, MassTransit, ...).
/// Requires no additional packages and never throws into the host application.
/// </summary>
public sealed class DiagnosticSourceListener : IObserver<DiagnosticListener>, IDisposable
{
    private const string HttpListenerName = "HttpHandlerDiagnosticListener";
    private const string SqlClientListenerName = "SqlClientDiagnosticListener";
    private const string EfCoreListenerName = "Microsoft.EntityFrameworkCore";

    private const string HttpRequestOut = "System.Net.Http.HttpRequestOut";
    private const string HttpRequestOutStop = "System.Net.Http.HttpRequestOut.Stop";
    private const string HttpException = "System.Net.Http.Exception";

    private const string EfCommandPrefix = "Microsoft.EntityFrameworkCore.Database.Command.";
    private const string EfExecuting = EfCommandPrefix + "CommandExecuting";
    private const string EfExecuted = EfCommandPrefix + "CommandExecuted";
    private const string EfError = EfCommandPrefix + "CommandError";
    private const string EfCanceled = EfCommandPrefix + "CommandCanceled";

    private readonly IRuntimeLens _engine;
    private readonly RuntimeLensEngine? _core;
    private readonly RuntimeLensOptions _options;
    private readonly List<IDisposable> _subscriptions = new();
    private readonly object _subscriptionLock = new();
    private readonly ConditionalWeakTable<object, CommandStart> _sqlCommands = new();
    private static readonly ConditionalWeakTable<DbCommand, object> InterceptedCommands = new();
    private static readonly object InterceptedMarker = new();
    private bool _subscribed;
    private bool _disposed;

    private sealed class CommandStart
    {
        public long Timestamp { get; set; }
        public DateTime StartUtc { get; set; }
    }

    public DiagnosticSourceListener(IRuntimeLens engine, IOptions<RuntimeLensOptions>? options = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _core = engine as RuntimeLensEngine;
        _options = options?.Value ?? _core?.Options ?? new RuntimeLensOptions();
    }

    /// <summary>
    /// Starts listening. Calling the method more than once has no effect.
    /// </summary>
    public void Subscribe()
    {
        lock (_subscriptionLock)
        {
            if (_disposed || _subscribed || _core is null) return;
            _subscribed = true;

            if (_options.Instrumentation.EnableActivitySources)
            {
                _subscriptions.Add(new ActivityTelemetryListener(_core, _options));
            }
        }

        // Existing listeners are replayed synchronously, therefore subscribe outside the lock.
        var subscription = DiagnosticListener.AllListeners.Subscribe(this);
        AddSubscription(subscription);
    }

    public void OnNext(DiagnosticListener value)
    {
        if (value is null) return;

        switch (value.Name)
        {
            case HttpListenerName when _options.EnableHttpTracking:
                AddSubscription(value.Subscribe(new EventObserver(OnHttpEvent), IsHttpEventEnabled));
                break;
            case SqlClientListenerName when _options.EnableSqlTracking:
                AddSubscription(value.Subscribe(new EventObserver(OnSqlClientEvent), static name => IsSqlClientEvent(name)));
                break;
            case EfCoreListenerName when _options.EnableSqlTracking:
                AddSubscription(value.Subscribe(new EventObserver(OnEfCoreEvent), static name => name is EfExecuting or EfExecuted or EfError or EfCanceled));
                break;
        }
    }

    private void AddSubscription(IDisposable subscription)
    {
        lock (_subscriptionLock)
        {
            if (!_disposed)
            {
                _subscriptions.Add(subscription);
                return;
            }
        }
        subscription.Dispose();
    }

    #region HttpClient

    private bool IsHttpEventEnabled(string name, object? request, object? _)
    {
        if (name is HttpRequestOutStop or HttpException) return true;
        if (name != HttpRequestOut) return false;

        // Returning false avoids an extra activity for calls that would not be recorded and have no ambient trace.
        if (RuntimeLensActivityContext.IsHttpSuppressed || !_core!.CanCaptureDependency()) return false;
        return request is not HttpRequestMessage message || !IsIgnoredUrl(message.RequestUri);
    }

    private void OnHttpEvent(string name, object payload)
    {
        var activity = Activity.Current;
        if (activity is null || activity.OperationName != HttpRequestOut) return;

        if (name == HttpException)
        {
            if (PropertyReader.Get(payload, "Exception") is Exception exception) ActivityMarkers.SetException(activity, exception);
            return;
        }

        if (name != HttpRequestOutStop || RuntimeLensActivityContext.IsHttpSuppressed) return;
        if (PropertyReader.Get(payload, "Request") is not HttpRequestMessage request || IsIgnoredUrl(request.RequestUri)) return;

        if (activity.Parent is { Kind: ActivityKind.Client } parent && ActivityMarkers.IsCaptured(parent))
        {
            // Transport of a client library that is already recorded (Elasticsearch, gRPC, Azure SDK): do not count the call
            // twice, but keep the propagated identifier so that the called service still links to its caller.
            ActivityMarkers.SetWireSpanId(parent, activity.SpanId.ToHexString());
            return;
        }

        var response = PropertyReader.Get(payload, "Response") as HttpResponseMessage;
        var status = PropertyReader.Get(payload, "RequestTaskStatus") is TaskStatus taskStatus ? taskStatus : TaskStatus.RanToCompletion;
        var captured = ActivityMarkers.GetException(activity);
        var isFaulted = status == TaskStatus.Faulted;
        var isCanceled = status == TaskStatus.Canceled;

        var uri = request.RequestUri;
        var method = request.Method.Method;
        var host = uri is { IsAbsoluteUri: true } ? uri.Authority : string.Empty;
        var path = uri is { IsAbsoluteUri: true } ? uri.AbsolutePath : uri?.ToString() ?? string.Empty;
        var statusCode = response != null ? (int)response.StatusCode : 0;

        var error = isCanceled ? "Outgoing HTTP request timed out or was canceled."
            : isFaulted ? captured?.Message ?? "Outgoing HTTP request failed."
            : string.Empty;

        var span = new TraceSnapshot
        {
            OperationName = $"HTTP {method} {host}{path}",
            Category = TelemetryCategories.HttpClient,
            Kind = TelemetrySpanKind.Client,
            StartTimestampUtc = activity.StartTimeUtc,
            DurationMs = GetDurationMs(activity),
            HttpStatusCode = statusCode > 0 ? statusCode : null,
            HttpDetails = new HttpDiagnosticInfo
            {
                Method = method,
                Url = uri?.ToString() ?? string.Empty,
                Host = host,
                StatusCode = statusCode,
                DurationMs = GetDurationMs(activity),
                IsOutgoing = true,
                IsTimeout = isCanceled,
                ErrorMessage = error
            }
        };

        span.Tags.Add(new DiagnosticTag("http.client.method", method));
        span.Tags.Add(new DiagnosticTag("http.client.host", host));

        if (isFaulted || isCanceled)
        {
            span.Exception = captured != null && isFaulted
                ? DiagnosticExceptionInfo.FromException(captured)
                : new DiagnosticExceptionInfo { Type = isCanceled ? typeof(TaskCanceledException).FullName! : typeof(HttpRequestException).FullName!, Message = error };
        }

        _core!.CaptureDependency(span, activity);
        _engine.Metrics.Counter("http.client.requests", "count").Increment();
        _engine.Metrics.Histogram("http.client.duration", "ms").Record(span.DurationMs);
    }

    private static double GetDurationMs(Activity activity)
        => (activity.Duration > TimeSpan.Zero ? activity.Duration : DateTime.UtcNow - activity.StartTimeUtc).TotalMilliseconds;

    private bool IsIgnoredUrl(Uri? uri)
    {
        if (uri is null) return true;
        var path = uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString;
        if (NoiseFilter.IsNoisePath(path)) return true;

        // Telemetry exporters must not generate telemetry about themselves.
        if (path.EndsWith("/v1/traces", StringComparison.Ordinal) ||
            path.EndsWith("/v1/metrics", StringComparison.Ordinal) ||
            path.EndsWith("/v1/logs", StringComparison.Ordinal) ||
            path.StartsWith("/opentelemetry.proto.collector.", StringComparison.Ordinal))
        {
            return true;
        }

        var filters = _options.Filters;
        if (!filters.TrackDashboardRequests && RuntimeHelper.MatchesPathPrefix(path, filters.DashboardRoutePrefix)) return true;

        if (filters.IgnoredPaths.Count > 0)
        {
            foreach (var ignored in filters.IgnoredPaths)
            {
                if (RuntimeHelper.MatchesPathPrefix(path, ignored) || RuntimeHelper.ContainsIgnoreCase(uri.OriginalString, ignored)) return true;
            }
        }

        return false;
    }

    #endregion

    #region SQL

    private static bool IsSqlClientEvent(string name)
        => name.EndsWith(".WriteCommandBefore", StringComparison.Ordinal) ||
           name.EndsWith(".WriteCommandAfter", StringComparison.Ordinal) ||
           name.EndsWith(".WriteCommandError", StringComparison.Ordinal);

    private void OnSqlClientEvent(string name, object payload)
    {
        if (RuntimeLensActivityContext.IsSqlProviderSuppressed || !_core!.CanCaptureDependency()) return;
        if (PropertyReader.Get(payload, "Command") is not DbCommand command) return;

        if (name.EndsWith("Before", StringComparison.Ordinal))
        {
            var start = _sqlCommands.GetValue(command, static _ => new CommandStart());
            start.Timestamp = RuntimeHelper.GetTimestamp();
            start.StartUtc = DateTime.UtcNow;
            return;
        }

        if (!_sqlCommands.TryGetValue(command, out var started) || started.Timestamp == 0) return;
        var durationMs = RuntimeHelper.GetElapsedMilliseconds(started.Timestamp);
        started.Timestamp = 0;

        var exception = name.EndsWith("Error", StringComparison.Ordinal) ? PropertyReader.Get(payload, "Exception") as Exception : null;
        CaptureCommand(_core, command, started.StartUtc, durationMs, exception);
    }

    private void OnEfCoreEvent(string name, object payload)
    {
        if (name == EfExecuting)
        {
            // EF Core reports the command itself; silence the ADO.NET provider until the command completes.
            if (!RuntimeLensActivityContext.IsSqlSuppressed) RuntimeLensActivityContext.SetSqlProviderSuppressed(true);
            return;
        }

        RuntimeLensActivityContext.SetSqlProviderSuppressed(false);
        if (RuntimeLensActivityContext.IsSqlSuppressed || !_core!.CanCaptureDependency()) return;
        if (PropertyReader.Get(payload, "Command") is not DbCommand command || InterceptedCommands.TryGetValue(command, out _)) return;

        var duration = PropertyReader.Get(payload, "Duration") is TimeSpan elapsed ? elapsed : TimeSpan.Zero;
        var startUtc = PropertyReader.Get(payload, "StartTime") is DateTimeOffset startTime ? startTime.UtcDateTime : DateTime.UtcNow - duration;
        var exception = name switch
        {
            EfError => PropertyReader.Get(payload, "Exception") as Exception ?? new InvalidOperationException("Database command failed."),
            EfCanceled => new OperationCanceledException("Database command was canceled."),
            _ => null
        };

        CaptureCommand(_core, command, startUtc, duration.TotalMilliseconds, exception);
    }

    /// <summary>
    /// Excludes a command that is reported by the EF Core interceptor. The command itself is marked because execution
    /// context changes made inside an interceptor are not guaranteed to reach the completion event.
    /// </summary>
    internal static void MarkIntercepted(DbCommand command) => InterceptedCommands.GetValue(command, static _ => InterceptedMarker);

    /// <summary>
    /// Records a completed ADO.NET command as a database span.
    /// </summary>
    internal static void CaptureCommand(RuntimeLensEngine engine, DbCommand command, DateTime startUtc, double durationMs, Exception? exception)
    {
        var connection = command.Connection;
        CaptureSql(engine, new SqlDiagnosticInfo
        {
            CommandText = command.CommandText ?? string.Empty,
            CommandType = GetCommandTypeName(command.CommandType),
            Database = connection?.Database ?? string.Empty,
            DataSource = connection?.DataSource ?? string.Empty,
            Provider = command.GetType().Namespace ?? "ADO.NET",
            DurationMs = durationMs,
            IsSuccess = exception is null,
            ErrorMessage = exception?.Message ?? string.Empty
        }, startUtc, exception != null ? DiagnosticExceptionInfo.FromException(exception) : null);
    }

    internal static void CaptureSql(
        RuntimeLensEngine engine,
        SqlDiagnosticInfo details,
        DateTime startUtc,
        DiagnosticExceptionInfo? exception,
        Activity? activity = null,
        Action<TraceSnapshot>? enrich = null)
    {
        var label = string.IsNullOrWhiteSpace(details.Database) ? "SQL" : details.Database;
        var span = new TraceSnapshot
        {
            OperationName = $"SQL {label}",
            Category = TelemetryCategories.Sql,
            Kind = TelemetrySpanKind.Client,
            StartTimestampUtc = startUtc,
            DurationMs = details.DurationMs,
            SqlDetails = details,
            Exception = exception
        };
        enrich?.Invoke(span);
        engine.CaptureDependency(span, activity);

        engine.Metrics.Counter("db.client.queries", "count").Increment();
        engine.Metrics.Histogram("db.client.duration", "ms").Record(details.DurationMs);
    }

    private static string GetCommandTypeName(CommandType type) => type switch
    {
        CommandType.StoredProcedure => nameof(CommandType.StoredProcedure),
        CommandType.TableDirect => nameof(CommandType.TableDirect),
        _ => nameof(CommandType.Text)
    };

    #endregion

    public void OnCompleted() { }
    public void OnError(Exception error) { }

    public void Dispose()
    {
        List<IDisposable> subscriptions;
        lock (_subscriptionLock)
        {
            if (_disposed) return;
            _disposed = true;
            subscriptions = new List<IDisposable>(_subscriptions);
            _subscriptions.Clear();
        }

        foreach (var subscription in subscriptions)
        {
            try { subscription.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Forwards events of one listener and isolates the host from collector failures.
    /// </summary>
    private sealed class EventObserver : IObserver<KeyValuePair<string, object?>>
    {
        private readonly Action<string, object> _handler;

        public EventObserver(Action<string, object> handler) => _handler = handler;

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is null) return;
            try { _handler(value.Key, value.Value); } catch { }
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    /// <summary>
    /// Reads public properties of diagnostic payloads, whose types are internal to the emitting library.
    /// </summary>
    private static class PropertyReader
    {
        private static readonly ConcurrentDictionary<(Type Type, string Name), PropertyInfo?> Cache = new();

        public static object? Get(object target, string name)
            => Cache.GetOrAdd((target.GetType(), name), static key => Find(key.Type, key.Name))?.GetValue(target);

#if NET6_0_OR_GREATER
        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Emitting libraries preserve the members of their diagnostic payloads.")]
#endif
        private static PropertyInfo? Find(Type type, string name) => type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
    }
}
