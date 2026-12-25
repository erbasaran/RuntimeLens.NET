using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Analytics;
using RuntimeLens.Exporters;
using RuntimeLens.Metrics;
using RuntimeLens.Options;
using RuntimeLens.Pipeline;
using RuntimeLens.Security;
using RuntimeLens.Storage;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens;

/// <summary>
/// Core high-performance diagnostic and APM engine processing traces, structured logs, metrics,
/// and runtime snapshots via a bounded asynchronous batch pipeline.
/// </summary>
public sealed class RuntimeLensEngine : IRuntimeLens, IDisposable, IAsyncDisposable
{
    private const int MaxFailureWaitMs = 2000;

    private bool _receivesRemoteTelemetry;

    private readonly TelemetryPipeline _pipeline;
    private readonly IRuntimeLensStore _store;
    private readonly bool _ownsStore;
    private readonly IRuntimeAnalysisEngine _analysisEngine;
    private readonly IMetricsRegistry _metricsRegistry;
    private readonly IDataMasker _masker;
    private readonly RuntimeLensOptions _options;
    private readonly ISamplingStrategy? _samplingStrategy;
    private readonly List<IRuntimeLensFilter> _filters;
    private readonly ConcurrentBag<IPlugin> _plugins = new();
    private readonly ConcurrentDictionary<Guid, Action<LogRecord>> _logSubscribers = new();
    private int _pluginsInitialized;
    private int _disposed;

    // Holds the active RuntimeLensScope, or a DroppedSpanScope while a sampled-out unit of work is running.
    private readonly AsyncLocal<ISpanScope?> _activeScope = new();
    private readonly MetricsRegistry? _builtInRegistry;
    private readonly Timer? _metricsTimer;
    private readonly CollectorExporter? _collector;

    public IStorageProvider Storage => _store;
    public IRuntimeLensStore Store => _store;
    public IRuntimeAnalysisEngine Analysis => _analysisEngine;
    public IMetricsRegistry Metrics => _metricsRegistry;
    public IDataMasker Masker => _masker;
    public RuntimeLensOptions Options => _options;

    public RuntimeLensScope? CurrentScope => _activeScope.Value as RuntimeLensScope;

    public RuntimeLensEngine(
        IOptions<RuntimeLensOptions> options,
        IStorageProvider? storageProvider = null,
        IRuntimeAnalysisEngine? analysisEngine = null,
        IMetricsRegistry? metricsRegistry = null,
        IDataMasker? dataMasker = null,
        ISamplingStrategy? samplingStrategy = null,
        IEnumerable<IRuntimeLensFilter>? filters = null,
        IEnumerable<IPlugin>? plugins = null,
        IEnumerable<INotificationProvider>? notificationProviders = null)
    {
        _options = options?.Value ?? new RuntimeLensOptions();
        _options.Validate();

        _masker = dataMasker ?? new SensitiveDataMasker(_options.Masking);
        _samplingStrategy = samplingStrategy;
        _filters = filters != null ? filters.Where(f => f is not null).ToList() : new List<IRuntimeLensFilter>();

        if (storageProvider is IRuntimeLensStore fullStore)
        {
            _store = fullStore;
            _ownsStore = false;
        }
        else if (storageProvider != null)
        {
            _store = new StorageProviderAdapter(storageProvider, _options.Storage, _options.Retention);
            _ownsStore = false;
        }
        else
        {
            _store = _options.Storage.Mode == StorageMode.File || _options.Storage.Provider == RuntimeLensStorageProvider.JsonLines
                ? new JsonLinesStorageProvider(_options.Storage, _options.Retention)
                : new InMemoryStorageProvider(_options.Storage, _options.Retention);
            _ownsStore = true;
        }

        _analysisEngine = analysisEngine ?? new RuntimeAnalysisEngine(_options);

        if (notificationProviders != null)
        {
            foreach (var provider in notificationProviders)
            {
                _analysisEngine.RegisterNotificationProvider(provider);
            }
        }

        _metricsRegistry = metricsRegistry ?? (_builtInRegistry = new MetricsRegistry(_options, _masker, EnqueueMetricPoint));

        if (plugins != null)
        {
            foreach (var plugin in plugins)
            {
                if (plugin is not null) _plugins.Add(plugin);
            }
        }

        if (_options.Collector.Endpoint != null)
        {
            _collector = new CollectorExporter(_options.Collector, maxItemsPerBatch: _options.Pipeline.BatchSize);
        }

        _pipeline = new TelemetryPipeline(_options.Pipeline, PrepareBatch, PersistBatchAsync);

        if (_builtInRegistry != null && _options.EnableMetrics)
        {
            var interval = _options.Performance.MetricFlushInterval < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : _options.Performance.MetricFlushInterval;
            var restoreFlow = !ExecutionContext.IsFlowSuppressed();
            if (restoreFlow) ExecutionContext.SuppressFlow();
            try
            {
                _metricsTimer = new Timer(static state => ((MetricsRegistry)state!).Flush(), _builtInRegistry, interval, interval);
            }
            finally
            {
                if (restoreFlow) ExecutionContext.RestoreFlow();
            }
        }
    }

    public ISpanScope StartScope(string operationName, string category = "Custom")
    {
        if (!_options.EnableTracing || RuntimeLensActivityContext.IsInstrumentationSuppressed)
            return NoOpSpanScope.Instance;

        var active = _activeScope.Value;
        if (active is DroppedSpanScope)
            return NoOpSpanScope.Instance;

        var name = operationName ?? "Span";
        var effectiveCategory = string.IsNullOrWhiteSpace(category) ? TelemetryCategories.Custom : category;
        if (ShouldIgnoreOperation(name, effectiveCategory))
            return NoOpSpanScope.Instance;

        var parent = active as RuntimeLensScope;
        if (parent is null && !ShouldSample(name, GetAmbientTraceId()))
            return Drop();

        var identity = RuntimeLensScope.CreateIdentity(this, name, null, null, parent);
        return Activate(new RuntimeLensScope(this, name, effectiveCategory, identity, parent, null, alreadySampled: true));
    }

    /// <summary>
    /// Starts the entry scope of an inbound request. The scope adopts the identifiers of the ambient server activity so that
    /// calls made by other services link to it through W3C trace context.
    /// </summary>
    internal ISpanScope StartServerScope(string operationName, string category, string? traceParent = null, string? traceState = null)
    {
        if (!_options.EnableTracing || RuntimeLensActivityContext.IsInstrumentationSuppressed)
            return NoOpSpanScope.Instance;

        if (ShouldIgnoreOperation(operationName, category))
            return NoOpSpanScope.Instance;

        // A nested pipeline branch (for example a re-executed error page) is part of the request that is already recorded.
        if (_activeScope.Value != null)
            return StartScope(operationName, category);

        var activity = Activity.Current;
        Activity? owned = null;
        if (activity is null || activity.IdFormat != ActivityIdFormat.W3C)
        {
            // Hosting did not create an activity: start one so that outbound calls still propagate the trace.
            owned = new Activity("RuntimeLens.HttpRequestIn").SetIdFormat(ActivityIdFormat.W3C);
            if (!string.IsNullOrEmpty(traceParent))
            {
                owned.SetParentId(traceParent!);
                owned.TraceStateString = traceState;
            }
            activity = owned.Start();
        }

        var traceId = activity.TraceId.ToHexString();
        if (!ShouldSample(operationName, traceId))
        {
            owned?.Dispose();
            return Drop();
        }

        ActivityMarkers.MarkScope(activity, this);
        var identity = new ScopeIdentity
        {
            TraceId = traceId,
            SpanId = activity.SpanId.ToHexString(),
            ParentSpanId = activity.ParentSpanId != default ? activity.ParentSpanId.ToHexString() : string.Empty,
            Kind = TelemetrySpanKind.Server,
            IsEntry = true,
            Baggage = RuntimeLensActivityContext.ExtractBaggage(activity),
            OwnedActivity = owned
        };

        return Activate(new RuntimeLensScope(this, operationName, category, identity, null, null, alreadySampled: true));
    }

    /// <summary>
    /// Starts the entry scope of a consumed message and continues the trace of its producer.
    /// </summary>
    internal ISpanScope StartConsumerScope(string operationName, MessagingDiagnosticInfo details, string? traceParent, string? traceState)
    {
        if (!_options.EnableTracing || !_options.EnableMessagingTracking || RuntimeLensActivityContext.IsInstrumentationSuppressed)
            return NoOpSpanScope.Instance;

        if (ShouldIgnoreOperation(operationName, TelemetryCategories.Messaging))
            return NoOpSpanScope.Instance;

        // Messages handled inside a larger unit of work belong to that unit of work.
        if (_activeScope.Value != null)
        {
            var nested = StartScope(operationName, TelemetryCategories.Messaging);
            if (nested is RuntimeLensScope nestedScope)
            {
                nestedScope.Snapshot.Kind = TelemetrySpanKind.Consumer;
                nestedScope.SetMessagingDetails(details);
            }
            return nested;
        }

        var activity = new Activity("RuntimeLens.MessageProcess").SetIdFormat(ActivityIdFormat.W3C);
        var hasProducer = !string.IsNullOrEmpty(traceParent) && ActivityContext.TryParse(traceParent, traceState, out _);
        if (hasProducer)
        {
            activity.SetParentId(traceParent!);
            activity.TraceStateString = traceState;
        }
        activity.Start();

        var traceId = activity.TraceId.ToHexString();
        if (!ShouldSample(operationName, traceId))
        {
            activity.Dispose();
            return Drop();
        }

        ActivityMarkers.MarkScope(activity, this);
        var scope = new RuntimeLensScope(this, operationName, TelemetryCategories.Messaging, new ScopeIdentity
        {
            TraceId = traceId,
            SpanId = activity.SpanId.ToHexString(),
            ParentSpanId = hasProducer ? activity.ParentSpanId.ToHexString() : string.Empty,
            Kind = TelemetrySpanKind.Consumer,
            IsEntry = true,
            Baggage = RuntimeLensActivityContext.ExtractBaggage(activity),
            OwnedActivity = activity
        }, null, null, alreadySampled: true);
        scope.SetMessagingDetails(details);
        return Activate(scope);
    }

    internal RuntimeLensScope StartInternalScope(string operationName, string category, DateTime? explicitStartUtc = null)
    {
        var parent = CurrentScope;
        var identity = RuntimeLensScope.CreateIdentity(this, operationName, null, null, parent);
        return Activate(new RuntimeLensScope(this, operationName, category, identity, parent, explicitStartUtc, alreadySampled: parent != null));
    }

    private RuntimeLensScope Activate(RuntimeLensScope scope)
    {
        _activeScope.Value = scope;
        return scope;
    }

    private DroppedSpanScope Drop()
    {
        var dropped = new DroppedSpanScope(this);
        _activeScope.Value = dropped;
        return dropped;
    }

    public void RestoreActiveScope(RuntimeLensScope? parentScope)
    {
        _activeScope.Value = parentScope;
    }

    /// <summary>
    /// Returns <c>false</c> when an automatically collected operation must not be recorded in the current context.
    /// </summary>
    internal bool CanCaptureDependency()
        => _options.EnableTracing && !RuntimeLensActivityContext.IsInstrumentationSuppressed && _activeScope.Value is not DroppedSpanScope &&
           !ActivityMarkers.BelongsToOtherEngine(Activity.Current, this);

    /// <summary>
    /// Records an operation that already completed, without creating a scope or touching the execution context.
    /// Identifiers are resolved from the supplied activity, the active scope, or the ambient activity, in that order.
    /// </summary>
    internal void CaptureDependency(TraceSnapshot span, Activity? activity = null)
    {
        if (!CanCaptureDependency()) return;
        CaptureDependency(span, ResolveDependencyContext(span.Kind, activity));
    }

    /// <summary>
    /// Resolves where an operation belongs in the current trace. Collectors that learn about the outcome on another thread
    /// (broker acknowledgements, Redis profiling) resolve the context when the operation starts and record it later.
    /// </summary>
    internal DependencyContext ResolveDependencyContext(TelemetrySpanKind kind, Activity? activity = null)
    {
        var scope = CurrentScope;
        var parentActivity = activity != null ? activity.Parent : Activity.Current;
        if (parentActivity != null && !ActivityMarkers.IsCaptured(parentActivity)) parentActivity = null;
        var spanId = activity != null ? ActivityMarkers.GetSpanId(activity) : string.Empty;

        // A recorded client activity started inside the active scope is the closer parent (for example a broker publish that
        // wraps a socket call). Otherwise the scope wins: nested scopes do not create activities of their own.
        if (parentActivity != null && (scope is null || (!ActivityMarkers.IsScope(parentActivity) && parentActivity.StartTimeUtc >= scope.StartTimestampUtc)))
        {
            return new DependencyContext(ActivityMarkers.GetTraceId(parentActivity), spanId, ActivityMarkers.GetSpanId(parentActivity), scope, hasLocalParent: true);
        }

        if (scope != null) return new DependencyContext(scope.TraceId, spanId, scope.SpanId, scope, hasLocalParent: true);

        if (activity != null)
        {
            var remoteParent = kind is TelemetrySpanKind.Consumer or TelemetrySpanKind.Server ? ActivityMarkers.GetRemoteParentSpanId(activity) : string.Empty;
            return new DependencyContext(ActivityMarkers.GetTraceId(activity), spanId, remoteParent, null, hasLocalParent: false);
        }

        return new DependencyContext(RuntimeLensActivityContext.NewTraceId(), spanId, string.Empty, null, hasLocalParent: false);
    }

    /// <summary>
    /// Records a completed operation within a context resolved earlier.
    /// </summary>
    internal void CaptureDependency(TraceSnapshot span, DependencyContext context)
    {
        if (!_options.EnableTracing || ShouldIgnoreOperation(span.OperationName, span.Category)) return;
        if (!context.HasLocalParent && !ShouldSample(span.OperationName, context.TraceId)) return;

        span.TraceId = context.TraceId;
        span.ParentSpanId = context.ParentSpanId;
        span.SpanId = context.SpanId.Length > 0 ? context.SpanId : RuntimeLensActivityContext.NewSpanId();
        span.IsEntry = !context.HasLocalParent && span.Kind is (TelemetrySpanKind.Consumer or TelemetrySpanKind.Server);
        span.ServiceName = _options.ServiceName;
        span.Environment = _options.Environment;
        span.InstanceId = _options.InstanceId;
        span.ThreadId = Environment.CurrentManagedThreadId;
        span.CallTree = new CallTreeNode
        {
            Id = span.SpanId,
            OperationName = span.OperationName,
            Component = span.Category,
            DurationMs = span.DurationMs,
            StartTimestampUtc = span.StartTimestampUtc
        };

        _pipeline.TryEnqueue(TelemetryEnvelope.FromTrace(span));
        context.Scope?.AddChildCallTreeNode(span.CallTree);
    }

    public void TrackException(Exception exception)
    {
        CurrentScope?.TrackException(exception);
    }

    public void AddTag(string key, string value)
    {
        CurrentScope?.AddTag(key, value);
    }

    public void RecordMetric(string name, double value, string unit = "")
    {
        if (!_options.EnableMetrics || string.IsNullOrWhiteSpace(name) || !TelemetryNormalizer.IsFinite(value)) return;

        CurrentScope?.RecordMetric(name, value, unit);
        _metricsRegistry.Gauge(name, unit).Set(value);
    }

    public void RecordLog(string message)
    {
        if (!_options.EnableLogging || string.IsNullOrEmpty(message)) return;

        var active = CurrentScope;
        active?.RecordLogMessage(message);

        EnqueueLog(new LogRecord
        {
            TimestampUtc = DateTime.UtcNow,
            Severity = LogSeverity.Information,
            Category = active?.Category ?? "Application",
            Message = message
        }, active);
    }

    public void RecordLog(LogRecord logRecord)
    {
        if (!_options.EnableLogging || logRecord is null) return;

        var active = CurrentScope;
        EnqueueLog(logRecord, active);

        // Errors are shown next to the span they belong to; the full log stream stays queryable through the log store.
        active?.RecordLogMessage($"[{logRecord.Severity}] [{logRecord.Category}] {logRecord.Message}");
    }

    private void EnqueueLog(LogRecord record, RuntimeLensScope? active)
    {
        if (string.IsNullOrEmpty(record.ServiceName)) record.ServiceName = _options.ServiceName;
        if (string.IsNullOrEmpty(record.Environment)) record.Environment = _options.Environment;
        if (string.IsNullOrEmpty(record.InstanceId)) record.InstanceId = _options.InstanceId;

        // Texts wait in memory until the worker masks and shortens them. It needs some context beyond the final length to recognize secrets.
        record.Message = RuntimeHelper.Truncate(record.Message, _options.Performance.MaxLogMessageLength * 2);

        if (active != null)
        {
            if (string.IsNullOrEmpty(record.TraceId)) record.TraceId = active.TraceId;
            if (string.IsNullOrEmpty(record.SpanId)) record.SpanId = active.SpanId;
            if (string.IsNullOrEmpty(record.Endpoint)) record.Endpoint = active.Snapshot.Endpoint;
        }

        _pipeline.TryEnqueue(TelemetryEnvelope.FromLog(record));
    }

    public void RecordRuntimeSnapshot(RuntimeMetricsSnapshot snapshot)
    {
        if (!_options.EnableRuntimeMetrics || snapshot is null) return;
        _pipeline.TryEnqueue(TelemetryEnvelope.FromRuntimeSnapshot(snapshot));
    }

    public void CaptureSnapshot(TraceSnapshot snapshot)
        => CaptureSnapshotInternal(snapshot, alreadySampled: false);

    internal void CaptureSnapshotInternal(TraceSnapshot snapshot, bool alreadySampled)
    {
        if (!_options.EnableTracing || snapshot is null) return;

        if (!alreadySampled && ShouldIgnoreOperation(snapshot.OperationName, snapshot.Category))
            return;

        if (!alreadySampled && !ShouldSample(snapshot.OperationName, snapshot.TraceId))
            return;

        if (string.IsNullOrEmpty(snapshot.ServiceName)) snapshot.ServiceName = _options.ServiceName;
        if (string.IsNullOrEmpty(snapshot.Environment)) snapshot.Environment = _options.Environment;
        if (string.IsNullOrEmpty(snapshot.InstanceId)) snapshot.InstanceId = _options.InstanceId;

        _pipeline.TryEnqueue(TelemetryEnvelope.FromTrace(snapshot));
    }

    /// <summary>Whether this process receives the telemetry of others and therefore watches over their services too.</summary>
    internal bool ReceivesRemoteTelemetry => Volatile.Read(ref _receivesRemoteTelemetry);

    public ValueTask IngestBatchAsync(TelemetryIngestBatch batch, CancellationToken cancellationToken = default)
    {
        if (batch is null) return default;
        Volatile.Write(ref _receivesRemoteTelemetry, true);

        foreach (var trace in batch.Traces)
        {
            if (trace is null) continue;
            if (string.IsNullOrEmpty(trace.ServiceName)) trace.ServiceName = batch.ServiceName;
            if (string.IsNullOrEmpty(trace.Environment)) trace.Environment = batch.Environment;
            if (string.IsNullOrEmpty(trace.InstanceId)) trace.InstanceId = batch.InstanceId;
            _pipeline.TryEnqueue(TelemetryEnvelope.FromTrace(trace));
        }

        foreach (var log in batch.Logs)
        {
            if (log is null) continue;
            if (string.IsNullOrEmpty(log.ServiceName)) log.ServiceName = batch.ServiceName;
            if (string.IsNullOrEmpty(log.Environment)) log.Environment = batch.Environment;
            if (string.IsNullOrEmpty(log.InstanceId)) log.InstanceId = batch.InstanceId;
            _pipeline.TryEnqueue(TelemetryEnvelope.FromLog(log));
        }

        foreach (var metric in batch.Metrics)
        {
            if (metric is null) continue;
            if (string.IsNullOrEmpty(metric.ServiceName)) metric.ServiceName = batch.ServiceName;
            if (string.IsNullOrEmpty(metric.Environment)) metric.Environment = batch.Environment;
            if (string.IsNullOrEmpty(metric.InstanceId)) metric.InstanceId = batch.InstanceId;
            EnqueueMetricPoint(metric);
        }

        foreach (var snap in batch.RuntimeSnapshots)
        {
            if (snap is null) continue;
            if (string.IsNullOrEmpty(snap.ServiceName)) snap.ServiceName = batch.ServiceName;
            if (string.IsNullOrEmpty(snap.Environment)) snap.Environment = batch.Environment;
            if (string.IsNullOrEmpty(snap.InstanceId)) snap.InstanceId = batch.InstanceId;
            _pipeline.TryEnqueue(TelemetryEnvelope.FromRuntimeSnapshot(snap));
        }

        return default;
    }

    /// <summary>
    /// Ingests a batch once the queue has room for it. Returns <c>false</c> when it is still full after <paramref name="maxWait"/>:
    /// nothing was accepted then, and the sender should repeat the request later.
    /// </summary>
    public async ValueTask<bool> TryIngestBatchAsync(TelemetryIngestBatch batch, TimeSpan maxWait, CancellationToken cancellationToken = default)
    {
        if (batch is null) return true;

        var count = batch.Traces.Count + batch.Logs.Count + batch.Metrics.Count + batch.RuntimeSnapshots.Count;
        if (!await _pipeline.TryReserveAsync(count, maxWait, cancellationToken).ConfigureAwait(false)) return false;
        try
        {
            await IngestBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _pipeline.ReleaseReservation(count);
        }
    }

    public PipelineStats GetPipelineStats() => _pipeline.GetStats();

    /// <summary>Reason why telemetry could not be stored, or <c>null</c> when the last attempt succeeded.</summary>
    public string? LastStorageError => _pipeline.LastError;

    /// <summary>Delivery state of the central collector connection, or <c>null</c> when no collector is configured.</summary>
    public CollectorExportStatus? GetCollectorStatus() => _collector?.GetStatus();

    public Task FlushAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        _builtInRegistry?.Flush();
        return _pipeline.FlushAsync(timeout ?? TimeSpan.FromSeconds(3), cancellationToken);
    }

    public void RegisterPlugin(IPlugin plugin)
    {
        if (plugin is null) return;
        _plugins.Add(plugin);

        if (Volatile.Read(ref _pluginsInitialized) != 0)
        {
            _ = Task.Run(async () =>
            {
                try { await plugin.InitializeAsync(this, CancellationToken.None).ConfigureAwait(false); } catch { }
            });
        }
    }

    public async Task InitializePluginsAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _pluginsInitialized, 1) != 0)
            return;

        foreach (var plugin in _plugins)
        {
            try
            {
                await plugin.InitializeAsync(this, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Isolate plugin initialization errors
            }
        }
    }

    public IDisposable SubscribeToLogs(Action<LogRecord> callback)
    {
        var id = Guid.NewGuid();
        _logSubscribers[id] = callback;
        return new LogSubscription(_logSubscribers, id);
    }

    private void EnqueueMetricPoint(MetricPoint point)
    {
        if (!_options.EnableMetrics || point is null) return;
        _pipeline.TryEnqueue(TelemetryEnvelope.FromMetric(point));
    }

    private bool ShouldIgnoreOperation(string? operationName, string? category)
    {
        if (!string.IsNullOrEmpty(operationName) && _options.Filters.IgnoredNamespaces.Count > 0)
        {
            foreach (var ns in _options.Filters.IgnoredNamespaces)
            {
                if (operationName!.StartsWith(ns, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        if (_filters.Count > 0)
        {
            for (var i = 0; i < _filters.Count; i++)
            {
                try
                {
                    if (_filters[i].ShouldIgnore(operationName ?? string.Empty, category ?? string.Empty))
                        return true;
                }
                catch
                {
                    // Isolate custom filter errors
                }
            }
        }

        return false;
    }

    private static string? GetAmbientTraceId()
        => Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.TraceId.ToHexString() : null;

    private bool ShouldSample(string? operationName, string? traceId)
    {
        if (_samplingStrategy != null)
        {
            try
            {
                if (!_samplingStrategy.ShouldSample(operationName ?? string.Empty))
                    return false;
            }
            catch
            {
                // Fail-open on custom strategy error
            }
        }

        if (!_options.Performance.EnableSampling || _options.Sampling.Rate >= 1.0) return true;
        if (_options.Sampling.Rate <= 0.0) return false;

        // Deciding from the trace identifier makes every service with the same rate keep or drop the same distributed trace.
        return GetSamplingValue(traceId) < _options.Sampling.Rate;
    }

    private static double GetSamplingValue(string? traceId)
    {
        if (traceId is { Length: 32 } &&
            uint.TryParse(traceId.Substring(24), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
        {
            return value / (uint.MaxValue + 1.0);
        }

        return RuntimeHelper.GetRandomDouble();
    }

    /// <summary>
    /// Runs on the telemetry worker: masks sensitive data, normalizes spans, evaluates alert rules, and notifies live subscribers.
    /// </summary>
    private void PrepareBatch(TelemetryBatch batch)
    {
        for (var i = batch.Traces.Count - 1; i >= 0; i--)
        {
            try
            {
                SanitizeSnapshot(batch.Traces[i]);
                TelemetryNormalizer.Normalize(batch.Traces[i]);
            }
            catch
            {
                // A span that cannot be masked must never reach storage.
                batch.Traces.RemoveAt(i);
            }
        }

        var now = DateTime.UtcNow;
        for (var i = batch.Logs.Count - 1; i >= 0; i--)
        {
            try
            {
                SanitizeLog(batch.Logs[i]);
                batch.Logs[i].TimestampUtc = TelemetryNormalizer.NormalizeTimestamp(batch.Logs[i].TimestampUtc, now);
            }
            catch
            {
                batch.Logs.RemoveAt(i);
            }
        }

        batch.Metrics.RemoveAll(static m => !TelemetryNormalizer.IsFinite(m.Value));
        foreach (var metric in batch.Metrics) metric.TimestampUtc = TelemetryNormalizer.NormalizeTimestamp(metric.TimestampUtc, now);
        foreach (var snapshot in batch.RuntimeSnapshots) snapshot.TimestampUtc = TelemetryNormalizer.NormalizeTimestamp(snapshot.TimestampUtc, now);

        foreach (var trace in batch.Traces)
        {
            try { AddAlerts(batch, _analysisEngine.Analyze(trace)); } catch { }
        }

        foreach (var log in batch.Logs)
        {
            try { AddAlerts(batch, _analysisEngine.AnalyzeLog(log)); } catch { }
            NotifyLogSubscribers(log);
        }

        _collector?.Enqueue(batch, _options);
    }

    private static void AddAlerts(TelemetryBatch batch, IReadOnlyList<DiagnosticAlert> alerts)
    {
        if (alerts.Count > 0) batch.Alerts.AddRange(alerts);
    }

    private void SanitizeSnapshot(TraceSnapshot snapshot)
    {
        var masking = _options.Masking.Enabled;
        var maxTagLength = _options.Performance.MaxTagValueLength;

        for (var i = 0; i < snapshot.Tags.Count; i++)
        {
            var tag = snapshot.Tags[i];
            var value = RuntimeHelper.Truncate(masking ? _masker.MaskKeyValue(tag.Key, tag.Value) : tag.Value, maxTagLength);
            if (!ReferenceEquals(value, tag.Value)) snapshot.Tags[i] = new DiagnosticTag(tag.Key, value);
            snapshot.CallTree.Metadata[tag.Key] = RuntimeHelper.Truncate(value, 256);
        }

        for (var i = 0; i < snapshot.Logs.Count; i++)
        {
            var message = snapshot.Logs[i];
            snapshot.Logs[i] = RuntimeHelper.Truncate(masking ? _masker.MaskText(message) : message, _options.Performance.MaxLogMessageLength);
        }

        if (!masking) return;

        SanitizeValues(snapshot.Baggage, masking: true, maxTagLength);

        if (snapshot.SqlDetails != null)
        {
            snapshot.SqlDetails.CommandText = _masker.MaskSql(snapshot.SqlDetails.CommandText);
            snapshot.SqlDetails.ErrorMessage = _masker.MaskText(snapshot.SqlDetails.ErrorMessage);
        }

        if (snapshot.HttpDetails != null)
        {
            snapshot.HttpDetails.Url = _masker.MaskUrl(snapshot.HttpDetails.Url);
            snapshot.HttpDetails.ErrorMessage = _masker.MaskText(snapshot.HttpDetails.ErrorMessage);
        }

        if (snapshot.RedisDetails != null)
        {
            snapshot.RedisDetails.ErrorMessage = _masker.MaskText(snapshot.RedisDetails.ErrorMessage);
        }

        if (snapshot.MessagingDetails != null)
        {
            snapshot.MessagingDetails.ErrorMessage = _masker.MaskText(snapshot.MessagingDetails.ErrorMessage);
        }

        if (snapshot.Exception != null)
        {
            snapshot.Exception.Message = _masker.MaskText(snapshot.Exception.Message);
        }
    }

    private void SanitizeLog(LogRecord record)
    {
        var masking = _options.Masking.Enabled;
        record.Message = RuntimeHelper.Truncate(masking ? _masker.MaskText(record.Message) : record.Message, _options.Performance.MaxLogMessageLength);

        if (masking && record.Exception != null)
        {
            record.Exception.Message = _masker.MaskText(record.Exception.Message);
        }

        SanitizeValues(record.Properties, masking, _options.Performance.MaxTagValueLength);
    }

    /// <summary>Masks and shortens the values of a dictionary, which usually needs no change at all.</summary>
    private void SanitizeValues(Dictionary<string, string> values, bool masking, int maxLength)
    {
        if (values.Count == 0) return;

        List<KeyValuePair<string, string>>? changes = null;
        foreach (var pair in values)
        {
            var value = RuntimeHelper.Truncate(masking ? _masker.MaskKeyValue(pair.Key, pair.Value) : pair.Value, maxLength);
            if (!ReferenceEquals(value, pair.Value)) (changes ??= new List<KeyValuePair<string, string>>()).Add(new KeyValuePair<string, string>(pair.Key, value));
        }

        if (changes is null) return;
        foreach (var change in changes) values[change.Key] = change.Value;
    }

    private void NotifyLogSubscribers(LogRecord record)
    {
        if (_logSubscribers.IsEmpty) return;
        foreach (var sub in _logSubscribers.Values)
        {
            try { sub(record); } catch { }
        }
    }

    /// <summary>
    /// Stores each kind of telemetry on its own, so that a problem with one of them does not keep the others from being written.
    /// Parts that already succeeded are skipped when the pipeline repeats a batch.
    /// </summary>
    private async ValueTask PersistBatchAsync(TelemetryBatch batch, CancellationToken ct)
    {
        Exception? error = null;
        foreach (var part in TelemetryBatch.AllParts)
        {
            if (batch.IsStored(part)) continue;

            var started = Stopwatch.GetTimestamp();
            try
            {
                await StorePartAsync(batch, part, ct).ConfigureAwait(false);
                batch.MarkStored(part);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                error ??= ex;

                // The database does not respond. Waiting for another timeout per part would only hold up the queue.
                if (RuntimeHelper.GetElapsedMilliseconds(started) > MaxFailureWaitMs) break;
            }
        }

        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
        if (_plugins.IsEmpty) return;

        foreach (var snapshot in batch.Traces)
        {
            foreach (var plugin in _plugins)
            {
                try
                {
                    await plugin.OnTraceCapturedAsync(snapshot, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Isolate plugin failures
                }
            }
        }
    }

    private async ValueTask StorePartAsync(TelemetryBatch batch, TelemetryParts part, CancellationToken ct)
    {
        switch (part)
        {
            case TelemetryParts.Traces:
                if (batch.Traces.Count > 0) await _store.StoreTracesBatchAsync(batch.Traces, ct).ConfigureAwait(false);
                break;
            case TelemetryParts.Logs:
                if (batch.Logs.Count > 0) await _store.StoreLogsBatchAsync(batch.Logs, ct).ConfigureAwait(false);
                break;
            case TelemetryParts.Metrics:
                if (batch.Metrics.Count > 0) await _store.StoreMetricsBatchAsync(batch.Metrics, ct).ConfigureAwait(false);
                break;
            case TelemetryParts.RuntimeSnapshots:
                if (batch.RuntimeSnapshots.Count > 0) await _store.StoreRuntimeSnapshotsBatchAsync(batch.RuntimeSnapshots, ct).ConfigureAwait(false);
                break;
            case TelemetryParts.Alerts:
                foreach (var alert in batch.Alerts) await _store.StoreAlertAsync(alert, ct).ConfigureAwait(false);
                break;
        }
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _metricsTimer?.Dispose();
        _builtInRegistry?.Flush();
        await _pipeline.DisposeAsync().ConfigureAwait(false);
        if (_collector != null) await _collector.DisposeAsync().ConfigureAwait(false);

        if (_ownsStore && _store is IDisposable disposableStore)
        {
            disposableStore.Dispose();
        }
    }

    private sealed class LogSubscription : IDisposable
    {
        private readonly ConcurrentDictionary<Guid, Action<LogRecord>> _map;
        private readonly Guid _id;

        public LogSubscription(ConcurrentDictionary<Guid, Action<LogRecord>> map, Guid id)
        {
            _map = map;
            _id = id;
        }

        public void Dispose() => _map.TryRemove(_id, out _);
    }
}
