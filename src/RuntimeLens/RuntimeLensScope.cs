using System.Diagnostics;
using System.Globalization;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using RuntimeLens.Exporters;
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
/// Scope of a unit of work that sampling decided not to record. While it is active every nested operation is skipped too,
/// so a dropped request never leaves orphaned child spans behind.
/// </summary>
internal sealed class DroppedSpanScope : ISpanScope
{
    private readonly RuntimeLensEngine _engine;
    private int _disposed;

    public DroppedSpanScope(RuntimeLensEngine engine) => _engine = engine;

    public string TraceId => string.Empty;
    public string SpanId => string.Empty;
    public void AddTag(string key, string value) { }
    public void RecordMetric(string name, double value, string unit = "") { }
    public void TrackException(Exception exception) { }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _engine.RestoreActiveScope(null);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }
}

/// <summary>
/// Correlation identifiers and role assigned to a scope when it starts.
/// </summary>
internal readonly struct ScopeIdentity
{
    public string TraceId { get; init; }
    public string SpanId { get; init; }
    public string ParentSpanId { get; init; }
    public TelemetrySpanKind Kind { get; init; }
    public bool IsEntry { get; init; }
    public Dictionary<string, string>? Baggage { get; init; }
    public Activity? OwnedActivity { get; init; }
}

/// <summary>
/// High-performance, thread-safe scope for capturing method execution duration, memory allocation,
/// GC telemetry, and W3C Activity correlation. Values are masked on the telemetry worker, never on the calling thread.
/// </summary>
public sealed class RuntimeLensScope : ISpanScope
{
    private const int MaxLogsPerSpan = 100;
    private const int MaxChildrenPerNode = 200;
    private const int MaxTagsPerSpan = 128;
    private const int MaxMetricsPerSpan = 128;

    /// <summary>
    /// Every span carries the tree of its children for the call tree view. Recursive code could otherwise create trees that are too deep
    /// to serialize, and nested loops trees with many thousands of nodes. The spans themselves are always recorded.
    /// </summary>
    private const int MaxTreeDepth = RuntimeLensJsonContext.MaxDepth / 4;
    private const int MaxTreeNodes = 1000;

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
    private List<IScopeAttachment>? _attachments;
    private double? _explicitDurationMs;
    private int _droppedChildren;
    private int _treeDepth = 1;
    private int _treeNodes = 1;
    private bool _completed;

    public string TraceId => Snapshot.TraceId;
    public string SpanId => Snapshot.SpanId;
    public string ParentSpanId => Snapshot.ParentSpanId;
    public string OperationName => Snapshot.OperationName;
    public string Category => Snapshot.Category;
    public DateTime StartTimestampUtc => Snapshot.StartTimestampUtc;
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
        : this(engine, operationName, category, CreateIdentity(engine, operationName, traceId, parentSpanId, parentScope), parentScope, explicitStartUtc, alreadySampled)
    {
    }

    internal RuntimeLensScope(
        RuntimeLensEngine engine,
        string operationName,
        string category,
        ScopeIdentity identity,
        RuntimeLensScope? parentScope,
        DateTime? explicitStartUtc,
        bool alreadySampled)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _parentScope = parentScope;
        _alreadySampled = alreadySampled;
        _activity = identity.OwnedActivity;
        _trackMemory = engine.Options.EnableMemoryTracking;
        _trackGc = engine.Options.EnableGcTracking;
        _startThreadId = Environment.CurrentManagedThreadId;

        var startUtc = explicitStartUtc ?? DateTime.UtcNow;
        var name = operationName ?? "Span";
        var effectiveCategory = string.IsNullOrWhiteSpace(category) ? TelemetryCategories.Custom : category;

        Snapshot = new TraceSnapshot
        {
            TraceId = identity.TraceId,
            SpanId = identity.SpanId,
            ParentSpanId = identity.ParentSpanId,
            Kind = identity.Kind,
            IsEntry = identity.IsEntry,
            OperationName = name,
            Category = effectiveCategory,
            ServiceName = engine.Options.ServiceName,
            Environment = engine.Options.Environment,
            InstanceId = engine.Options.InstanceId,
            StartTimestampUtc = startUtc,
            ThreadId = _startThreadId,
            ThreadName = Thread.CurrentThread.Name ?? string.Empty,
            CallTree = new CallTreeNode
            {
                Id = identity.SpanId,
                OperationName = name,
                Component = effectiveCategory,
                StartTimestampUtc = startUtc
            }
        };

        if (identity.Baggage is { Count: > 0 })
        {
            Snapshot.Baggage = identity.Baggage;
        }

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

    /// <summary>
    /// Resolves identifiers for an in-process scope. Every scope receives its own span identifier; the ambient activity is
    /// only used as the parent.
    /// </summary>
    internal static ScopeIdentity CreateIdentity(RuntimeLensEngine engine, string? operationName, string? traceId, string? parentSpanId, RuntimeLensScope? parentScope)
    {
        var ambient = Activity.Current;
        var owned = RuntimeLensActivityContext.Source.HasListeners()
            ? RuntimeLensActivityContext.Source.StartActivity(operationName ?? "Span", ActivityKind.Internal)
            : null;

        var hasAmbient = ambient != null && ambient.IdFormat == ActivityIdFormat.W3C;
        if (owned is null && !hasAmbient && parentScope is null && string.IsNullOrEmpty(traceId) && string.IsNullOrEmpty(parentSpanId))
        {
            // Root of a background job or console command: without an activity, outbound calls would start unrelated traces.
            owned = new Activity("RuntimeLens.Scope").SetIdFormat(ActivityIdFormat.W3C).Start();
        }
        if (owned != null) ActivityMarkers.MarkScope(owned, engine);

        var ownsIdentity = owned is { IdFormat: ActivityIdFormat.W3C };
        var parentIsRecorded = parentScope != null || !string.IsNullOrEmpty(parentSpanId) || (hasAmbient && ActivityMarkers.IsCaptured(ambient!));

        return new ScopeIdentity
        {
            TraceId = FirstNonEmpty(traceId, parentScope?.TraceId) ?? (hasAmbient ? ActivityMarkers.GetTraceId(ambient!) : ownsIdentity ? owned!.TraceId.ToHexString() : RuntimeLensActivityContext.NewTraceId()),
            SpanId = ownsIdentity ? owned!.SpanId.ToHexString() : RuntimeLensActivityContext.NewSpanId(),
            ParentSpanId = FirstNonEmpty(parentSpanId, parentScope?.SpanId) ?? (hasAmbient && ActivityMarkers.IsCaptured(ambient!) ? ActivityMarkers.GetSpanId(ambient!) : string.Empty),
            Kind = TelemetrySpanKind.Internal,
            IsEntry = !parentIsRecorded,
            Baggage = parentScope is null ? RuntimeLensActivityContext.ExtractBaggage(ambient) : null,
            OwnedActivity = owned
        };
    }

    private static string? FirstNonEmpty(string? first, string? second)
        => !string.IsNullOrEmpty(first) ? first : !string.IsNullOrEmpty(second) ? second : null;

    public void AddTag(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        // Keep enough context for the worker to recognize secrets that straddle the final truncation point.
        var bounded = RuntimeHelper.Truncate(value, _engine.Options.Performance.MaxTagValueLength * 2);

        lock (_mutationLock)
        {
            if (_completed || Snapshot.Tags.Count >= MaxTagsPerSpan) return;
            Snapshot.Tags.Add(new DiagnosticTag(key, bounded));
        }

        if (_activity is { } activity && ReferenceEquals(activity.Source, RuntimeLensActivityContext.Source)) activity.SetTag(key, _engine.Masker.MaskKeyValue(key, bounded));
    }

    public void RecordMetric(string name, double value, string unit = "")
    {
        if (!_engine.Options.EnableMetrics || string.IsNullOrWhiteSpace(name) || !TelemetryNormalizer.IsFinite(value)) return;

        lock (_mutationLock)
        {
            if (_completed || Snapshot.Metrics.Count >= MaxMetricsPerSpan) return;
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
        lock (_mutationLock)
        {
            if (_completed) return;
            Snapshot.Exception = info;
        }

        if (_activity is { } activity && ReferenceEquals(activity.Source, RuntimeLensActivityContext.Source)) activity.SetStatus(ActivityStatusCode.Error, _engine.Masker.MaskText(info.Message));
    }

    public void RecordLogMessage(string message)
    {
        if (string.IsNullOrEmpty(message)) return;
        var bounded = RuntimeHelper.Truncate(message, _engine.Options.Performance.MaxLogMessageLength * 2);

        lock (_mutationLock)
        {
            if (_completed || Snapshot.Logs.Count >= MaxLogsPerSpan) return;
            Snapshot.Logs.Add(bounded);
        }
    }

    public void SetEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return;
        lock (_mutationLock)
        {
            if (!_completed) Snapshot.Endpoint = endpoint;
        }
    }

    public void SetHttpStatusCode(int statusCode)
    {
        lock (_mutationLock)
        {
            if (!_completed) Snapshot.HttpStatusCode = statusCode;
        }
    }

    public void SetHttpDetails(HttpDiagnosticInfo details)
    {
        if (details is null) return;

        lock (_mutationLock)
        {
            if (_completed) return;
            Snapshot.HttpDetails = details;
            if (details.IsOutgoing) Snapshot.Kind = TelemetrySpanKind.Client;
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
        lock (_mutationLock)
        {
            if (_completed) return;
            Snapshot.SqlDetails = details;
            Snapshot.Kind = TelemetrySpanKind.Client;
        }
    }

    public void SetRedisDetails(RedisDiagnosticInfo details)
    {
        if (details is null) return;
        lock (_mutationLock)
        {
            if (_completed) return;
            Snapshot.RedisDetails = details;
            Snapshot.Kind = TelemetrySpanKind.Client;
        }
    }

    public void SetMessagingDetails(MessagingDiagnosticInfo details)
    {
        if (details is null) return;
        lock (_mutationLock)
        {
            if (!_completed) Snapshot.MessagingDetails = details;
        }
    }

    public void SetExplicitDuration(double durationMs)
    {
        if (durationMs >= 0)
        {
            _explicitDurationMs = durationMs;
        }
    }

    /// <summary>
    /// Returns collector state that is released together with the scope, creating it on first use.
    /// </summary>
    internal T GetOrAttach<T>(Func<RuntimeLensScope, T> factory) where T : class, IScopeAttachment
    {
        lock (_mutationLock)
        {
            if (_attachments != null)
            {
                foreach (var attachment in _attachments)
                {
                    if (attachment is T existing) return existing;
                }
            }

            var created = factory(this);
            (_attachments ??= new List<IScopeAttachment>(1)).Add(created);
            return created;
        }
    }

    /// <summary>
    /// Attaches a completed child operation. Nodes are immutable at this point, which keeps the tree safe to serialize on
    /// the telemetry worker while the application continues.
    /// </summary>
    internal void AddChildCallTreeNode(CallTreeNode childNode, int depth = 1, int nodes = 1)
    {
        if (childNode is null) return;
        lock (_mutationLock)
        {
            if (_completed) return;

            if (depth >= MaxTreeDepth || (nodes > 1 && _treeNodes + nodes > MaxTreeNodes))
            {
                // The child stays visible without its own children, which are still part of the tree of the child's span.
                _droppedChildren += nodes - 1;
                childNode = WithoutChildren(childNode);
                depth = nodes = 1;
            }

            if (Snapshot.CallTree.Children.Count >= MaxChildrenPerNode || _treeNodes >= MaxTreeNodes)
            {
                _droppedChildren++;
                return;
            }

            Snapshot.CallTree.Children.Add(childNode);
            _treeDepth = Math.Max(_treeDepth, depth + 1);
            _treeNodes += nodes;
        }
    }

    /// <summary>Copies a node. The original belongs to a span which the telemetry worker may be writing at this moment.</summary>
    private static CallTreeNode WithoutChildren(CallTreeNode node) => new()
    {
        Id = node.Id,
        OperationName = node.OperationName,
        Component = node.Component,
        DurationMs = node.DurationMs,
        MemoryAllocatedBytes = node.MemoryAllocatedBytes,
        StartTimestampUtc = node.StartTimestampUtc
    };

    public void Dispose()
    {
        var elapsedSinceStart = RuntimeHelper.GetElapsedMilliseconds(_startTimestamp);
        CompleteAttachments();

        lock (_mutationLock)
        {
            if (_completed) return;

            var elapsedMs = _explicitDurationMs ?? elapsedSinceStart;
            long allocatedBytes = 0;

            // Guard against bogus cross-thread deltas when async/await resumes on a different ThreadPool thread
            if (_trackMemory && Environment.CurrentManagedThreadId == _startThreadId)
            {
                allocatedBytes = Math.Max(0, RuntimeHelper.GetAllocatedBytesForCurrentThread() - _initialMemory);
            }

            if (_trackGc)
            {
                Snapshot.Gen0Collections = Math.Max(0, GC.CollectionCount(0) - _gen0Initial);
                Snapshot.Gen1Collections = Math.Max(0, GC.CollectionCount(1) - _gen1Initial);
                Snapshot.Gen2Collections = Math.Max(0, GC.CollectionCount(2) - _gen2Initial);
            }

            Snapshot.DurationMs = elapsedMs;
            Snapshot.MemoryAllocatedBytes = allocatedBytes;
            Snapshot.CallTree.DurationMs = elapsedMs;
            Snapshot.CallTree.MemoryAllocatedBytes = allocatedBytes;

            if (Snapshot.HttpDetails is { DurationMs: <= 0 } http) http.DurationMs = elapsedMs;
            if (Snapshot.SqlDetails is { DurationMs: <= 0 } sql) sql.DurationMs = elapsedMs;
            if (Snapshot.RedisDetails is { DurationMs: <= 0 } redis) redis.DurationMs = elapsedMs;
            if (Snapshot.MessagingDetails is { DurationMs: <= 0 } messaging) messaging.DurationMs = elapsedMs;

            if (_droppedChildren > 0)
            {
                Snapshot.Tags.Add(new DiagnosticTag("runtimelens.omitted_children", _droppedChildren.ToString(CultureInfo.InvariantCulture)));
            }

            if (Snapshot.CallTree.Children.Count > 1)
            {
                Snapshot.CallTree.Children.Sort(static (a, b) => a.StartTimestampUtc.CompareTo(b.StartTimestampUtc));
            }

            _completed = true;
        }

        _activity?.Dispose();
        _engine.CaptureSnapshotInternal(Snapshot, _alreadySampled);
        _parentScope?.AddChildCallTreeNode(Snapshot.CallTree, _treeDepth, _treeNodes);
        _engine.RestoreActiveScope(_parentScope);
    }

    private void CompleteAttachments()
    {
        List<IScopeAttachment>? attachments;
        lock (_mutationLock)
        {
            attachments = _completed ? null : _attachments;
            _attachments = null;
        }

        if (attachments is null) return;
        foreach (var attachment in attachments)
        {
            try { attachment.OnScopeCompleting(); } catch { }
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }
}
