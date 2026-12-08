using System.Threading.Channels;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;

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
    public TraceSnapshot? Trace { get; }
    public LogRecord? Log { get; }
    public MetricPoint? Metric { get; }
    public RuntimeMetricsSnapshot? RuntimeSnapshot { get; }

    private TelemetryEnvelope(TelemetryKind kind, TraceSnapshot? trace, LogRecord? log, MetricPoint? metric, RuntimeMetricsSnapshot? runtimeSnapshot)
    {
        Kind = kind;
        Trace = trace;
        Log = log;
        Metric = metric;
        RuntimeSnapshot = runtimeSnapshot;
    }

    public static TelemetryEnvelope FromTrace(TraceSnapshot snapshot) => new(TelemetryKind.Trace, snapshot, null, null, null);
    public static TelemetryEnvelope FromLog(LogRecord log) => new(TelemetryKind.Log, null, log, null, null);
    public static TelemetryEnvelope FromMetric(MetricPoint metric) => new(TelemetryKind.Metric, null, null, metric, null);
    public static TelemetryEnvelope FromRuntimeSnapshot(RuntimeMetricsSnapshot snap) => new(TelemetryKind.RuntimeSnapshot, null, null, null, snap);
}

internal sealed class TelemetryBatch
{
    public List<TraceSnapshot> Traces { get; } = new();
    public List<LogRecord> Logs { get; } = new();
    public List<MetricPoint> Metrics { get; } = new();
    public List<RuntimeMetricsSnapshot> RuntimeSnapshots { get; } = new();

    public int TotalCount => Traces.Count + Logs.Count + Metrics.Count + RuntimeSnapshots.Count;

    public void Add(TelemetryEnvelope envelope)
    {
        switch (envelope.Kind)
        {
            case TelemetryKind.Trace when envelope.Trace != null:
                Traces.Add(envelope.Trace);
                break;
            case TelemetryKind.Log when envelope.Log != null:
                Logs.Add(envelope.Log);
                break;
            case TelemetryKind.Metric when envelope.Metric != null:
                Metrics.Add(envelope.Metric);
                break;
            case TelemetryKind.RuntimeSnapshot when envelope.RuntimeSnapshot != null:
                RuntimeSnapshots.Add(envelope.RuntimeSnapshot);
                break;
        }
    }

    public void Clear()
    {
        Traces.Clear();
        Logs.Clear();
        Metrics.Clear();
        RuntimeSnapshots.Clear();
    }
}

/// <summary>
/// High-performance bounded asynchronous telemetry pipeline supporting batching, configurable backpressure,
/// dropped event metrics, controlled retries, error isolation, and graceful shutdown draining.
/// </summary>
internal sealed class TelemetryPipeline : IAsyncDisposable
{
    private readonly Channel<TelemetryEnvelope> _channel;
    private readonly PipelineOptions _options;
    private readonly Func<TelemetryBatch, CancellationToken, ValueTask> _batchHandler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;

    private long _enqueuedCount;
    private long _processedCount;
    private long _droppedCount;
    private long _failedCount;
    private long _batchesFlushed;
    private int _currentDepth;
    private int _disposed;

    public TelemetryPipeline(PipelineOptions options, Func<TelemetryBatch, CancellationToken, ValueTask> batchHandler)
    {
        _options = options ?? new PipelineOptions();
        _batchHandler = batchHandler ?? throw new ArgumentNullException(nameof(batchHandler));

        var capacity = Math.Max(16, _options.QueueCapacity);
        var fullMode = _options.DropPolicy switch
        {
            QueueFullPolicy.DropNewest => BoundedChannelFullMode.DropWrite,
            QueueFullPolicy.Wait => BoundedChannelFullMode.Wait,
            _ => BoundedChannelFullMode.DropOldest
        };

        var channelOptions = new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = fullMode
        };

#if NET7_0_OR_GREATER
        _channel = Channel.CreateBounded<TelemetryEnvelope>(channelOptions, _ =>
        {
            Interlocked.Increment(ref _droppedCount);
            DecrementDepthSafely();
        });
#else
        _channel = Channel.CreateBounded<TelemetryEnvelope>(channelOptions);
#endif

        _workerTask = Task.Run(ProcessLoopAsync);
    }

    public bool TryEnqueue(TelemetryEnvelope envelope)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Increment(ref _droppedCount);
            return false;
        }

        if (_options.DropPolicy == QueueFullPolicy.Wait)
        {
            if (_channel.Writer.TryWrite(envelope))
            {
                Interlocked.Increment(ref _enqueuedCount);
                Interlocked.Increment(ref _currentDepth);
                return true;
            }

            // Never block request thread indefinitely even under Wait policy
            if (_channel.Writer.TryWrite(envelope))
            {
                Interlocked.Increment(ref _enqueuedCount);
                Interlocked.Increment(ref _currentDepth);
                return true;
            }

            Interlocked.Increment(ref _droppedCount);
            return false;
        }

#if !NET7_0_OR_GREATER
        if (_options.DropPolicy == QueueFullPolicy.DropOldest && Volatile.Read(ref _currentDepth) >= Math.Max(16, _options.QueueCapacity))
        {
            Interlocked.Increment(ref _droppedCount);
        }
#endif

        if (_channel.Writer.TryWrite(envelope))
        {
            Interlocked.Increment(ref _enqueuedCount);
            Interlocked.Increment(ref _currentDepth);
            return true;
        }

        Interlocked.Increment(ref _droppedCount);
        return false;
    }

    public PipelineStats GetStats() => new()
    {
        EnqueuedCount = Interlocked.Read(ref _enqueuedCount),
        ProcessedCount = Interlocked.Read(ref _processedCount),
        DroppedCount = Interlocked.Read(ref _droppedCount),
        FailedCount = Interlocked.Read(ref _failedCount),
        BatchesFlushed = Interlocked.Read(ref _batchesFlushed),
        CurrentQueueDepth = Math.Max(0, Volatile.Read(ref _currentDepth)),
        QueueCapacity = Math.Max(16, _options.QueueCapacity)
    };

    /// <summary>
    /// Flushes all currently queued items asynchronously (primarily useful in tests and clean shutdowns).
    /// </summary>
    public async Task FlushAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (Volatile.Read(ref _currentDepth) > 0 && DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(15, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ProcessLoopAsync()
    {
        var reader = _channel.Reader;
        var batch = new TelemetryBatch();
        var batchSize = Math.Max(1, _options.BatchSize);
        var flushInterval = TimeSpan.FromMilliseconds(Math.Max(50, _options.FlushIntervalMs));

        try
        {
            while (true)
            {
                var hasData = await reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false);
                if (!hasData)
                    break;

                var batchStart = DateTime.UtcNow;
                while (batch.TotalCount < batchSize)
                {
                    if (reader.TryRead(out var item))
                    {
                        DecrementDepthSafely();
                        batch.Add(item);
                    }
                    else
                    {
                        if (batch.TotalCount > 0)
                        {
                            var remaining = flushInterval - (DateTime.UtcNow - batchStart);
                            if (remaining <= TimeSpan.Zero)
                                break;

                            // Briefly coalesce concurrent items without adding noticeable latency
                            var waitMs = Math.Min(25, (int)remaining.TotalMilliseconds);
                            if (waitMs > 0)
                            {
                                await Task.Delay(waitMs, _cts.Token).ConfigureAwait(false);
                                if (!reader.TryPeek(out _))
                                    break;
                            }
                            else
                            {
                                break;
                            }
                        }
                        else
                        {
                            break;
                        }
                    }
                }

                if (batch.TotalCount > 0)
                {
                    await DispatchBatchWithRetryAsync(batch, _cts.Token).ConfigureAwait(false);
                    batch.Clear();
                }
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
        finally
        {
            // Final best-effort drain of any remaining items in the completed channel
            try
            {
                while (reader.TryRead(out var remaining))
                {
                    DecrementDepthSafely();
                    batch.Add(remaining);
                    if (batch.TotalCount >= batchSize)
                    {
                        await DispatchBatchWithRetryAsync(batch, CancellationToken.None).ConfigureAwait(false);
                        batch.Clear();
                    }
                }

                if (batch.TotalCount > 0)
                {
                    await DispatchBatchWithRetryAsync(batch, CancellationToken.None).ConfigureAwait(false);
                    batch.Clear();
                }
            }
            catch
            {
                // Shutdown drain must never throw
            }
        }
    }

    private async Task DispatchBatchWithRetryAsync(TelemetryBatch batch, CancellationToken ct)
    {
        var maxAttempts = Math.Max(1, _options.MaxRetryAttempts + 1);
        var retryDelayMs = Math.Max(10, _options.RetryDelayMs);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await _batchHandler(batch, ct).ConfigureAwait(false);
                Interlocked.Add(ref _processedCount, batch.TotalCount);
                Interlocked.Increment(ref _batchesFlushed);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                if (attempt == maxAttempts)
                {
                    Interlocked.Add(ref _failedCount, batch.TotalCount);
                    return;
                }

                try
                {
                    await Task.Delay(retryDelayMs * attempt, ct).ConfigureAwait(false);
                }
                catch
                {
                    Interlocked.Add(ref _failedCount, batch.TotalCount);
                    return;
                }
            }
        }
    }

    private void DecrementDepthSafely()
    {
        var val = Interlocked.Decrement(ref _currentDepth);
        if (val < 0)
        {
            Interlocked.CompareExchange(ref _currentDepth, 0, val);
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
            try
            {
                await Task.WhenAny(_workerTask, Task.Delay(500)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown cancellation errors
            }
        }

        _cts.Dispose();
    }
}
