using System.Threading.Channels;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens.Pipeline;

internal enum TelemetryKind
{
    Trace = 0,
    Log = 1,
    Metric = 2,
    RuntimeSnapshot = 3
}

internal readonly struct TelemetryEnvelope
{
    public TelemetryKind Kind { get; }
    public object Payload { get; }

    private TelemetryEnvelope(TelemetryKind kind, object payload)
    {
        Kind = kind;
        Payload = payload;
    }

    public static TelemetryEnvelope FromTrace(TraceSnapshot snapshot) => new(TelemetryKind.Trace, snapshot);
    public static TelemetryEnvelope FromLog(LogRecord log) => new(TelemetryKind.Log, log);
    public static TelemetryEnvelope FromMetric(MetricPoint metric) => new(TelemetryKind.Metric, metric);
    public static TelemetryEnvelope FromRuntimeSnapshot(RuntimeMetricsSnapshot snap) => new(TelemetryKind.RuntimeSnapshot, snap);
}

/// <summary>Parts of a batch that are stored independently of each other, in this order.</summary>
[Flags]
internal enum TelemetryParts
{
    None = 0,
    Traces = 1,
    Logs = 2,
    Metrics = 4,
    RuntimeSnapshots = 8,
    Alerts = 16
}

internal sealed class TelemetryBatch
{
    public static readonly TelemetryParts[] AllParts =
        { TelemetryParts.Traces, TelemetryParts.Logs, TelemetryParts.Metrics, TelemetryParts.RuntimeSnapshots, TelemetryParts.Alerts };

    private TelemetryParts _stored;

    public List<TraceSnapshot> Traces { get; } = new();
    public List<LogRecord> Logs { get; } = new();
    public List<MetricPoint> Metrics { get; } = new();
    public List<RuntimeMetricsSnapshot> RuntimeSnapshots { get; } = new();
    public List<DiagnosticAlert> Alerts { get; } = new();

    public int TotalCount => Traces.Count + Logs.Count + Metrics.Count + RuntimeSnapshots.Count;

    /// <summary>Number of items whose part has not been stored.</summary>
    public int UnstoredCount
        => (IsStored(TelemetryParts.Traces) ? 0 : Traces.Count)
            + (IsStored(TelemetryParts.Logs) ? 0 : Logs.Count)
            + (IsStored(TelemetryParts.Metrics) ? 0 : Metrics.Count)
            + (IsStored(TelemetryParts.RuntimeSnapshots) ? 0 : RuntimeSnapshots.Count);

    public bool IsStored(TelemetryParts part) => (_stored & part) != 0;

    public void MarkStored(TelemetryParts part) => _stored |= part;

    public void Add(TelemetryEnvelope envelope)
    {
        switch (envelope.Kind)
        {
            case TelemetryKind.Trace:
                Traces.Add((TraceSnapshot)envelope.Payload);
                break;
            case TelemetryKind.Log:
                Logs.Add((LogRecord)envelope.Payload);
                break;
            case TelemetryKind.Metric:
                Metrics.Add((MetricPoint)envelope.Payload);
                break;
            case TelemetryKind.RuntimeSnapshot:
                RuntimeSnapshots.Add((RuntimeMetricsSnapshot)envelope.Payload);
                break;
        }
    }
}

/// <summary>
/// High-performance bounded asynchronous telemetry pipeline supporting batching, configurable backpressure,
/// dropped event metrics, controlled retries, error isolation, and graceful shutdown draining.
/// Producers never block, never perform I/O, and never wait for storage.
/// </summary>
internal sealed class TelemetryPipeline : IAsyncDisposable
{
    private const int MaxRetryDelayMs = 5000;
    private const int PollDelayMs = 25;

    /// <summary>A pause in the traffic ends a batch early, so that a single request shows up without waiting for the flush interval.</summary>
    private const int MaxIdleMs = 250;

    /// <summary>
    /// Under load, everything waiting in the queue is written together up to this multiple of the batch size (and half of the queue
    /// capacity): storage handles a few large transactions much faster than many small ones.
    /// </summary>
    private const int MaxBacklogFactor = 32;

    private readonly Channel<TelemetryEnvelope> _channel;
    private readonly PipelineOptions _options;
    private readonly Action<TelemetryBatch> _prepare;
    private readonly Func<TelemetryBatch, CancellationToken, ValueTask> _persist;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;

    private long _enqueuedCount;
    private long _processedCount;
    private long _droppedCount;
    private long _failedCount;
    private long _batchesFlushed;
    private long _lastFlushTicks;
    private long _pending;
    private int _disposed;
    private int _flushRequests;
    private volatile string? _lastError;
    private long _reserved;

    public TelemetryPipeline(
        PipelineOptions options,
        Action<TelemetryBatch> prepare,
        Func<TelemetryBatch, CancellationToken, ValueTask> persist)
    {
        _options = options ?? new PipelineOptions();
        _prepare = prepare ?? throw new ArgumentNullException(nameof(prepare));
        _persist = persist ?? throw new ArgumentNullException(nameof(persist));

        var channelOptions = new BoundedChannelOptions(Capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = _options.DropPolicy switch
            {
                QueueFullPolicy.DropNewest => BoundedChannelFullMode.DropWrite,
                QueueFullPolicy.Wait => BoundedChannelFullMode.Wait,
                _ => BoundedChannelFullMode.DropOldest
            }
        };

        _channel = Channel.CreateBounded<TelemetryEnvelope>(channelOptions, _ =>
        {
            Interlocked.Increment(ref _droppedCount);
            Interlocked.Decrement(ref _pending);
        });

        // The worker must not inherit ambient state (activity, scopes, culture) from whichever request created the engine.
        if (ExecutionContext.IsFlowSuppressed())
        {
            _workerTask = Task.Run(ProcessLoopAsync);
        }
        else
        {
            using (ExecutionContext.SuppressFlow())
            {
                _workerTask = Task.Run(ProcessLoopAsync);
            }
        }
    }

    private int Capacity => Math.Max(16, _options.QueueCapacity);

    public bool TryEnqueue(TelemetryEnvelope envelope)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Increment(ref _droppedCount);
            return false;
        }

        // Count before writing: the worker may complete the item before this method returns.
        Interlocked.Increment(ref _pending);
        if (_channel.Writer.TryWrite(envelope))
        {
            Interlocked.Increment(ref _enqueuedCount);
            return true;
        }

        // Even with the Wait policy the calling thread is never blocked: telemetry is dropped instead of adding latency.
        Interlocked.Decrement(ref _pending);
        Interlocked.Increment(ref _droppedCount);
        return false;
    }

    /// <summary>
    /// Reserves room for items received from another process. Unlike application threads, a remote sender can wait and repeat its
    /// request, so nothing has to be dropped. Part of the queue stays free for the telemetry of this process.
    /// </summary>
    public async ValueTask<bool> TryReserveAsync(int count, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var limit = Capacity - Capacity / 10;
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var reserved = Interlocked.Add(ref _reserved, count);
            var depth = QueueDepth;
            if (depth + reserved <= limit || (depth == 0 && reserved == count)) return true;

            Interlocked.Add(ref _reserved, -count);
            if (DateTime.UtcNow >= deadline || Volatile.Read(ref _disposed) != 0) return false;
            await Task.Delay(PollDelayMs, cancellationToken).ConfigureAwait(false);
        }
    }

    public void ReleaseReservation(int count) => Interlocked.Add(ref _reserved, -count);

    private int QueueDepth => _channel.Reader.CanCount ? _channel.Reader.Count : (int)Math.Max(0, Interlocked.Read(ref _pending));

    /// <summary>Reason why the latest batch could not be stored, or <c>null</c> when it was stored.</summary>
    public string? LastError => _lastError;

    public PipelineStats GetStats() => new()
    {
        EnqueuedCount = Interlocked.Read(ref _enqueuedCount),
        ProcessedCount = Interlocked.Read(ref _processedCount),
        DroppedCount = Interlocked.Read(ref _droppedCount),
        FailedCount = Interlocked.Read(ref _failedCount),
        BatchesFlushed = Interlocked.Read(ref _batchesFlushed),
        LastFlushUtc = Interlocked.Read(ref _lastFlushTicks) is > 0 and var ticks ? new DateTime(ticks, DateTimeKind.Utc) : null,
        CurrentQueueDepth = QueueDepth,
        QueueCapacity = Capacity
    };

    /// <summary>
    /// Waits until every item enqueued so far has been persisted, dropped, or failed permanently.
    /// </summary>
    public async Task FlushAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        Interlocked.Increment(ref _flushRequests);
        try
        {
            while (Interlocked.Read(ref _pending) > 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _flushRequests);
        }
    }

    private async Task ProcessLoopAsync()
    {
        // Storage and notification traffic produced by the worker must never appear in the recorded telemetry.
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();

        var reader = _channel.Reader;
        var batchSize = Math.Max(1, _options.BatchSize);
        var maxBatchSize = Math.Max(batchSize, (int)Math.Min((long)batchSize * MaxBacklogFactor, Capacity / 2));
        var flushInterval = TimeSpan.FromMilliseconds(Math.Max(50, _options.FlushIntervalMs));
        var maxIdle = TimeSpan.FromMilliseconds(Math.Min(MaxIdleMs, flushInterval.TotalMilliseconds));

        try
        {
            while (await reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                var batch = new TelemetryBatch();
                var batchStart = DateTime.UtcNow;
                var lastArrival = batchStart;

                // Full batches are written at once. Below that, items are collected for up to the flush interval: one transaction or
                // request per interval costs far less than one for every few items.
                while (batch.TotalCount < batchSize)
                {
                    var before = batch.TotalCount;
                    var limit = Math.Max(batchSize, Math.Min(maxBatchSize, before + QueueDepth));
                    while (batch.TotalCount < limit && reader.TryRead(out var item)) batch.Add(item);

                    var now = DateTime.UtcNow;
                    if (batch.TotalCount > before) lastArrival = now;
                    if (batch.TotalCount >= batchSize || now - batchStart >= flushInterval || now - lastArrival >= maxIdle) break;
                    if (Volatile.Read(ref _flushRequests) > 0 || Volatile.Read(ref _disposed) != 0) break;

                    await Task.Delay(PollDelayMs, _cts.Token).ConfigureAwait(false);
                }

                await DispatchAsync(batch, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during forced shutdown timeout
        }
        catch
        {
            // Isolate unexpected pipeline errors completely
        }

        // Final best-effort drain of any remaining items in the completed channel
        var rest = new TelemetryBatch();
        while (reader.TryRead(out var remaining))
        {
            rest.Add(remaining);
            if (rest.TotalCount >= batchSize)
            {
                await DispatchAsync(rest, CancellationToken.None).ConfigureAwait(false);
                rest = new TelemetryBatch();
            }
        }
        await DispatchAsync(rest, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task DispatchAsync(TelemetryBatch batch, CancellationToken ct)
    {
        var count = batch.TotalCount;
        if (count == 0) return;

        try
        {
            // Preparation (masking, normalization, alert evaluation) runs exactly once, no matter how often persistence is retried.
            using (BackgroundPriority.Enter()) _prepare(batch);

            if (await PersistWithRetryAsync(batch, ct).ConfigureAwait(false))
            {
                Interlocked.Add(ref _processedCount, count);
                Interlocked.Increment(ref _batchesFlushed);
                Interlocked.Exchange(ref _lastFlushTicks, DateTime.UtcNow.Ticks);
            }
            else
            {
                var failed = Math.Min(count, batch.UnstoredCount);
                Interlocked.Add(ref _failedCount, failed);
                Interlocked.Add(ref _processedCount, count - failed);
            }
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Interlocked.Add(ref _failedCount, count);
        }
        finally
        {
            Interlocked.Add(ref _pending, -count);
        }
    }

    private async Task<bool> PersistWithRetryAsync(TelemetryBatch batch, CancellationToken ct)
    {
        var maxAttempts = Math.Max(1, _options.MaxRetryAttempts + 1);
        var retryDelayMs = Math.Max(10, _options.RetryDelayMs);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _persist(batch, ct).ConfigureAwait(false);
                _lastError = null;
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _lastError = ex.Message;

                // Exponential backoff gives a restarting database time, while new items wait in the bounded queue.
                await Task.Delay(Math.Min(MaxRetryDelayMs, retryDelayMs << Math.Min(attempt - 1, 10)), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                return false;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // 1. Signal no more writes so worker drains gracefully
        _channel.Writer.TryComplete();

        // 2. Wait for worker to finish draining up to ShutdownFlushTimeoutMs
        var timeoutMs = Math.Max(200, _options.ShutdownFlushTimeoutMs);
        var completedTask = await Task.WhenAny(_workerTask, Task.Delay(timeoutMs)).ConfigureAwait(false);

        if (completedTask != _workerTask)
        {
            // 3. Cancel only if graceful drain exceeded timeout
            _cts.Cancel();
            await Task.WhenAny(_workerTask, Task.Delay(500)).ConfigureAwait(false);
        }

        _cts.Dispose();
    }
}
