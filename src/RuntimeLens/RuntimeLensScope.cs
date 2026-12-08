using System.Diagnostics;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens;

/// <summary>
/// Zero-allocation no-op span scope returned when tracing is disabled or operation is filtered out.
/// </summary>
internal sealed class NoOpSpanScope : ISpanScope
{
    public static readonly NoOpSpanScope Instance = new();
    public string TraceId => string.Empty;
    public string SpanId => string.Empty;
    public void AddTag(string key, string value) { }
    public void RecordMetric(string name, double value, string unit = "") { }
    public void TrackException(Exception exception) { }
    public void Dispose() { }
    public ValueTask DisposeAsync() => default;
}

/// <summary>
/// High-performance, thread-safe scope for capturing method execution duration, memory allocation,
/// GC telemetry, and W3C Activity correlation.
/// </summary>
public sealed class RuntimeLensScope : ISpanScope
{
    private readonly RuntimeLensEngine _engine;
    private readonly RuntimeLensScope? _parentScope;
    private readonly Activity? _activity;
    private readonly object _mutationLock = new();
    private readonly long _startTimestamp;
    private readonly int _startThreadId;
    private readonly long _initialMemory;
    private readonly int _gen0Initial;
    private readonly int _gen1Initial;
    private readonly int _gen2Initial;
    private readonly bool _trackMemory;
    private readonly bool _trackGc;
    private readonly bool _alreadySampled;
    private double? _explicitDurationMs;
    private int _isDisposed;

    public string TraceId { get; }
    public string SpanId { get; }
    public string ParentSpanId { get; }
    public string OperationName { get; }
    public string Category { get; }
    public DateTime StartTimestampUtc { get; }
    public TraceSnapshot Snapshot { get; }

    public RuntimeLensScope(
        RuntimeLensEngine engine,
        string operationName,
        string category = "Custom",
        string? traceId = null,
        string? parentSpanId = null,
        RuntimeLensScope? parentScope = null,
        DateTime? explicitStartUtc = null,
        bool alreadySampled = false)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _parentScope = parentScope;
        _alreadySampled = alreadySampled;
        OperationName = operationName ?? "Span";
        Category = string.IsNullOrWhiteSpace(category) ? "Custom" : category;
        StartTimestampUtc = explicitStartUtc ?? DateTime.UtcNow;

        _activity = RuntimeLensActivityContext.Source.StartActivity(OperationName, ActivityKind.Internal);
        var (w3cTraceId, w3cSpanId, w3cParentSpanId, baggage) = RuntimeLensActivityContext.ExtractCurrentIds();

        TraceId = !string.IsNullOrEmpty(traceId) ? traceId! : w3cTraceId;
        SpanId = _activity != null ? _activity.SpanId.ToString() : w3cSpanId;
        ParentSpanId = !string.IsNullOrEmpty(parentSpanId) ? parentSpanId! : (parentScope?.SpanId ?? w3cParentSpanId);

        _trackMemory = _engine.Options.EnableMemoryTracking;
        _trackGc = _engine.Options.EnableGcTracking;
        _startThreadId = Environment.CurrentManagedThreadId;

        Snapshot = new TraceSnapshot
        {
            TraceId = TraceId,
            SpanId = SpanId,
            ParentSpanId = ParentSpanId,
            OperationName = OperationName,
            Category = Category,
            ServiceName = _engine.Options.ServiceName,
            Environment = _engine.Options.Environment,
            InstanceId = _engine.Options.InstanceId,
            StartTimestampUtc = StartTimestampUtc,
            ThreadId = _startThreadId,
            ThreadName = Thread.CurrentThread.Name ?? string.Empty,
            Baggage = baggage,
            CallTree = new CallTreeNode
            {
                Id = SpanId,
                OperationName = OperationName,
                Component = Category,
                StartTimestampUtc = StartTimestampUtc
            }
        };

        if (_trackGc)
        {
            _gen0Initial = GC.CollectionCount(0);
            _gen1Initial = GC.CollectionCount(1);
            _gen2Initial = GC.CollectionCount(2);
        }

        if (_trackMemory)
        {
            _initialMemory = RuntimeHelper.GetAllocatedBytesForCurrentThread();
        }

        _startTimestamp = RuntimeHelper.GetTimestamp();
    }

    public void AddTag(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var masked = _engine.Masker.MaskKeyValue(key, value);
        var truncated = RuntimeHelper.Truncate(masked, _engine.Options.Performance.MaxTagValueLength);

        lock (_mutationLock)
        {
            Snapshot.Tags.Add(new DiagnosticTag(key, truncated));
            Snapshot.CallTree.Metadata[key] = truncated;
        }

        _activity?.SetTag(key, truncated);
    }

    public void RecordMetric(string name, double value, string unit = "")
    {
        if (!_engine.Options.EnableMetrics || string.IsNullOrWhiteSpace(name)) return;

        lock (_mutationLock)
        {
            Snapshot.Metrics.Add(new DiagnosticMetric
            {
                Name = name,
                Value = value,
                Unit = unit ?? string.Empty
            });
        }
    }

    public void TrackException(Exception exception)
    {
        if (exception is null) return;

        var info = DiagnosticExceptionInfo.FromException(exception);
        info.Message = _engine.Masker.MaskText(info.Message);

        lock (_mutationLock)
        {
            Snapshot.Exception = info;
        }

        _activity?.SetStatus(ActivityStatusCode.Error, info.Message);
    }

    public void RecordLogMessage(string message)
    {
        if (string.IsNullOrEmpty(message)) return;
        var masked = RuntimeHelper.Truncate(_engine.Masker.MaskText(message), _engine.Options.Performance.MaxLogMessageLength);

        lock (_mutationLock)
        {
            Snapshot.Logs.Add(masked);
        }
    }

    public void SetEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return;
        lock (_mutationLock)
        {
            Snapshot.Endpoint = endpoint;
        }
    }

    public void SetHttpStatusCode(int statusCode)
    {
        lock (_mutationLock)
        {
            Snapshot.HttpStatusCode = statusCode;
        }
    }

    public void SetHttpDetails(HttpDiagnosticInfo details)
    {
        if (details is null) return;
        details.Url = _engine.Masker.MaskUrl(details.Url);
        if (!string.IsNullOrEmpty(details.ErrorMessage))
        {
            details.ErrorMessage = _engine.Masker.MaskText(details.ErrorMessage);
        }

        lock (_mutationLock)
        {
            Snapshot.HttpDetails = details;
            if (details.StatusCode > 0) Snapshot.HttpStatusCode = details.StatusCode;
            if (!string.IsNullOrEmpty(details.RouteTemplate) && string.IsNullOrEmpty(Snapshot.Endpoint))
            {
                Snapshot.Endpoint = $"{details.Method} {details.RouteTemplate}";
            }
        }
    }

    public void SetSqlDetails(SqlDiagnosticInfo details)
    {
        if (details is null) return;
        details.CommandText = _engine.Masker.MaskSql(details.CommandText);
        if (!string.IsNullOrEmpty(details.ErrorMessage))
        {
            details.ErrorMessage = _engine.Masker.MaskText(details.ErrorMessage);
        }

        lock (_mutationLock)
        {
            Snapshot.SqlDetails = details;
        }
    }

    public void SetRedisDetails(RedisDiagnosticInfo details)
    {
        if (details is null) return;
        if (!string.IsNullOrEmpty(details.ErrorMessage))
        {
            details.ErrorMessage = _engine.Masker.MaskText(details.ErrorMessage);
        }

        lock (_mutationLock)
        {
            Snapshot.RedisDetails = details;
        }
    }

    public void SetExplicitDuration(double durationMs)
    {
        if (durationMs >= 0)
        {
            _explicitDurationMs = durationMs;
        }
    }

    internal void AddChildCallTreeNode(CallTreeNode childNode)
    {
        if (childNode is null) return;
        lock (_mutationLock)
        {
            Snapshot.CallTree.Children.Add(childNode);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
            return;

        var elapsedMs = _explicitDurationMs ?? RuntimeHelper.GetElapsedMilliseconds(_startTimestamp);
        long allocatedBytes = 0;

        // Guard against bogus cross-thread deltas when async/await resumes on a different ThreadPool thread
        if (_trackMemory && Environment.CurrentManagedThreadId == _startThreadId)
        {
            var currentMemory = RuntimeHelper.GetAllocatedBytesForCurrentThread();
            allocatedBytes = Math.Max(0, currentMemory - _initialMemory);
        }

        int gen0 = 0, gen1 = 0, gen2 = 0;
        if (_trackGc)
        {
            gen0 = Math.Max(0, GC.CollectionCount(0) - _gen0Initial);
            gen1 = Math.Max(0, GC.CollectionCount(1) - _gen1Initial);
            gen2 = Math.Max(0, GC.CollectionCount(2) - _gen2Initial);
        }

        lock (_mutationLock)
        {
            Snapshot.DurationMs = elapsedMs;
            Snapshot.MemoryAllocatedBytes = allocatedBytes;
            Snapshot.Gen0Collections = gen0;
            Snapshot.Gen1Collections = gen1;
            Snapshot.Gen2Collections = gen2;

            Snapshot.CallTree.DurationMs = elapsedMs;
            Snapshot.CallTree.MemoryAllocatedBytes = allocatedBytes;

            if (Snapshot.HttpDetails != null && Snapshot.HttpDetails.DurationMs <= 0)
                Snapshot.HttpDetails.DurationMs = elapsedMs;
            if (Snapshot.SqlDetails != null && Snapshot.SqlDetails.DurationMs <= 0)
                Snapshot.SqlDetails.DurationMs = elapsedMs;
            if (Snapshot.RedisDetails != null && Snapshot.RedisDetails.DurationMs <= 0)
                Snapshot.RedisDetails.DurationMs = elapsedMs;
        }

        _activity?.Dispose();
        _engine.CaptureSnapshotInternal(Snapshot, _alreadySampled);
        _engine.RestoreActiveScope(_parentScope);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }
}
