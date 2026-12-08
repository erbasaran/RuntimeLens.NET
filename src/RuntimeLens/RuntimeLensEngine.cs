using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Metrics;
using RuntimeLens.Options;
using RuntimeLens.Pipeline;
using RuntimeLens.Security;
using RuntimeLens.Storage;
using RuntimeLens.Utils;

namespace RuntimeLens;

/// <summary>
/// Core high-performance diagnostic and APM engine processing traces, structured logs, metrics,
/// and runtime snapshots via a bounded asynchronous batch pipeline.
/// </summary>
public sealed class RuntimeLensEngine : IRuntimeLens, IDisposable, IAsyncDisposable
{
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

    private static readonly AsyncLocal<RuntimeLensScope?> ActiveScopeSlot = new();

    public IStorageProvider Storage => _store;
    public IRuntimeLensStore Store => _store;
    public IRuntimeAnalysisEngine Analysis => _analysisEngine;
    public IMetricsRegistry Metrics => _metricsRegistry;
    public IDataMasker Masker => _masker;
    public RuntimeLensOptions Options => _options;

    public RuntimeLensScope? CurrentScope => ActiveScopeSlot.Value;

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

        _metricsRegistry = metricsRegistry ?? new MetricsRegistry(_options, _masker, EnqueueMetricPoint);

        if (plugins != null)
        {
            foreach (var plugin in plugins)
            {
                if (plugin is not null) _plugins.Add(plugin);
            }
        }

        _pipeline = new TelemetryPipeline(_options.Pipeline, ProcessBatchAsync);
    }

    public ISpanScope StartScope(string operationName, string category = "Custom")
    {
        if (!_options.EnableTracing)
            return NoOpSpanScope.Instance;

        var opName = operationName ?? "Span";
        var cat = string.IsNullOrWhiteSpace(category) ? "Custom" : category;

        if (ShouldIgnoreOperation(opName, cat))
            return NoOpSpanScope.Instance;

        var parentScope = ActiveScopeSlot.Value;
        if (parentScope == null && !ShouldSample(opName))
            return NoOpSpanScope.Instance;

        var scope = new RuntimeLensScope(this, opName, cat, parentScope?.TraceId, parentScope?.SpanId, parentScope, alreadySampled: true);

        if (parentScope != null)
        {
            parentScope.AddChildCallTreeNode(scope.Snapshot.CallTree);
        }

        ActiveScopeSlot.Value = scope;
        return scope;
    }

    internal RuntimeLensScope StartInternalScope(string operationName, string category, DateTime? explicitStartUtc = null)
    {
        var parentScope = ActiveScopeSlot.Value;
        var scope = new RuntimeLensScope(this, operationName, category, parentScope?.TraceId, parentScope?.SpanId, parentScope, explicitStartUtc, alreadySampled: parentScope != null);

        if (parentScope != null)
        {
            parentScope.AddChildCallTreeNode(scope.Snapshot.CallTree);
        }

        ActiveScopeSlot.Value = scope;
        return scope;
    }

    public void RestoreActiveScope(RuntimeLensScope? parentScope)
    {
        ActiveScopeSlot.Value = parentScope;
    }

    public void TrackException(Exception exception)
    {
        ActiveScopeSlot.Value?.TrackException(exception);
    }

    public void AddTag(string key, string value)
    {
        ActiveScopeSlot.Value?.AddTag(key, value);
    }

    public void RecordMetric(string name, double value, string unit = "")
    {
        if (!_options.EnableMetrics || string.IsNullOrWhiteSpace(name)) return;

        ActiveScopeSlot.Value?.RecordMetric(name, value, unit);
        _metricsRegistry.Gauge(name, unit).Set(value);
    }

    public void RecordLog(string message)
    {
        if (!_options.EnableLogging || string.IsNullOrEmpty(message)) return;

        var active = ActiveScopeSlot.Value;
        active?.RecordLogMessage(message);

        var record = new LogRecord
        {
            TimestampUtc = DateTime.UtcNow,
            Severity = LogSeverity.Information,
            Category = active?.Category ?? "Application",
            Message = RuntimeHelper.Truncate(_masker.MaskText(message), _options.Performance.MaxLogMessageLength),
            ServiceName = _options.ServiceName,
            Environment = _options.Environment,
            InstanceId = _options.InstanceId,
            TraceId = active?.TraceId ?? string.Empty,
            SpanId = active?.SpanId ?? string.Empty,
            Endpoint = active?.Snapshot.Endpoint ?? string.Empty
        };

        _pipeline.TryEnqueue(TelemetryEnvelope.FromLog(record));
        NotifyLogSubscribers(record);
    }

    public void RecordLog(LogRecord logRecord)
    {
        if (!_options.EnableLogging || logRecord is null) return;

        var active = ActiveScopeSlot.Value;
        if (string.IsNullOrEmpty(logRecord.ServiceName)) logRecord.ServiceName = _options.ServiceName;
        if (string.IsNullOrEmpty(logRecord.Environment)) logRecord.Environment = _options.Environment;
        if (string.IsNullOrEmpty(logRecord.InstanceId)) logRecord.InstanceId = _options.InstanceId;
        if (active != null && !string.IsNullOrEmpty(active.TraceId)) logRecord.TraceId = active.TraceId;
        if (active != null && !string.IsNullOrEmpty(active.SpanId)) logRecord.SpanId = active.SpanId;
        if (string.IsNullOrEmpty(logRecord.Endpoint) && active != null) logRecord.Endpoint = active.Snapshot.Endpoint;

        logRecord.Message = RuntimeHelper.Truncate(_masker.MaskText(logRecord.Message), _options.Performance.MaxLogMessageLength);
        if (logRecord.Exception != null)
        {
            logRecord.Exception.Message = _masker.MaskText(logRecord.Exception.Message);
        }

        if (logRecord.Properties.Count > 0)
        {
            var keys = logRecord.Properties.Keys.ToList();
            foreach (var k in keys)
            {
                logRecord.Properties[k] = RuntimeHelper.Truncate(_masker.MaskKeyValue(k, logRecord.Properties[k]), _options.Performance.MaxTagValueLength);
            }
        }

        active?.RecordLogMessage($"[{logRecord.Severity}] [{logRecord.Category}] {logRecord.Message}");
        _pipeline.TryEnqueue(TelemetryEnvelope.FromLog(logRecord));
        NotifyLogSubscribers(logRecord);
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

        if (!alreadySampled && !ShouldSample(snapshot.OperationName))
            return;

        if (string.IsNullOrEmpty(snapshot.ServiceName)) snapshot.ServiceName = _options.ServiceName;
        if (string.IsNullOrEmpty(snapshot.Environment)) snapshot.Environment = _options.Environment;
        if (string.IsNullOrEmpty(snapshot.InstanceId)) snapshot.InstanceId = _options.InstanceId;

        SanitizeSnapshot(snapshot);
        _pipeline.TryEnqueue(TelemetryEnvelope.FromTrace(snapshot));
    }

    public ValueTask IngestBatchAsync(TelemetryIngestBatch batch, CancellationToken cancellationToken = default)
    {
        if (batch is null) return default;

        foreach (var trace in batch.Traces)
        {
            if (trace is null) continue;
            if (string.IsNullOrEmpty(trace.ServiceName)) trace.ServiceName = batch.ServiceName;
            if (string.IsNullOrEmpty(trace.Environment)) trace.Environment = batch.Environment;
            if (string.IsNullOrEmpty(trace.InstanceId)) trace.InstanceId = batch.InstanceId;
            SanitizeSnapshot(trace);
            _pipeline.TryEnqueue(TelemetryEnvelope.FromTrace(trace));
        }

        foreach (var log in batch.Logs)
        {
            if (log is null) continue;
            if (string.IsNullOrEmpty(log.ServiceName)) log.ServiceName = batch.ServiceName;
            if (string.IsNullOrEmpty(log.Environment)) log.Environment = batch.Environment;
            if (string.IsNullOrEmpty(log.InstanceId)) log.InstanceId = batch.InstanceId;
            RecordLog(log);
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

    public PipelineStats GetPipelineStats() => _pipeline.GetStats();

    public Task FlushAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => _pipeline.FlushAsync(timeout ?? TimeSpan.FromSeconds(3), cancellationToken);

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

    private bool ShouldSample(string? operationName)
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

        if (_options.Performance.EnableSampling && _options.Sampling.Rate < 1.0)
        {
            if (_options.Sampling.Rate <= 0.0)
                return false;

            if (RuntimeHelper.GetRandomDouble() > _options.Sampling.Rate)
                return false;
        }

        return true;
    }

    private void SanitizeSnapshot(TraceSnapshot snapshot)
    {
        if (!_options.Masking.Enabled) return;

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

        if (snapshot.Exception != null)
        {
            snapshot.Exception.Message = _masker.MaskText(snapshot.Exception.Message);
        }
    }

    private void NotifyLogSubscribers(LogRecord record)
    {
        if (_logSubscribers.IsEmpty) return;
        foreach (var sub in _logSubscribers.Values)
        {
            try { sub(record); } catch { }
        }
    }

    private async ValueTask ProcessBatchAsync(TelemetryBatch batch, CancellationToken ct)
    {
        if (batch.Traces.Count > 0)
        {
            // 1. Analyze traces and persist any fired alerts
            for (var i = 0; i < batch.Traces.Count; i++)
            {
                var snapshot = batch.Traces[i];
                var alerts = _analysisEngine.Analyze(snapshot);
                for (var a = 0; a < alerts.Count; a++)
                {
                    await _store.StoreAlertAsync(alerts[a], ct).ConfigureAwait(false);
                }
            }

            // 2. Persist traces as a single batch
            await _store.StoreTracesBatchAsync(batch.Traces, ct).ConfigureAwait(false);

            // 3. Notify registered plugins safely
            if (!_plugins.IsEmpty)
            {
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
        }

        if (batch.Logs.Count > 0)
        {
            for (var i = 0; i < batch.Logs.Count; i++)
            {
                var alerts = _analysisEngine.AnalyzeLog(batch.Logs[i]);
                for (var a = 0; a < alerts.Count; a++)
                {
                    await _store.StoreAlertAsync(alerts[a], ct).ConfigureAwait(false);
                }
            }

            await _store.StoreLogsBatchAsync(batch.Logs, ct).ConfigureAwait(false);
        }

        if (batch.Metrics.Count > 0)
        {
            await _store.StoreMetricsBatchAsync(batch.Metrics, ct).ConfigureAwait(false);
        }

        if (batch.RuntimeSnapshots.Count > 0)
        {
            await _store.StoreRuntimeSnapshotsBatchAsync(batch.RuntimeSnapshots, ct).ConfigureAwait(false);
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

        await _pipeline.DisposeAsync().ConfigureAwait(false);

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
