using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Pipeline;
using RuntimeLens.Tracing;

namespace RuntimeLens.Exporters;

/// <summary>
/// Delivery state of the connection to a central RuntimeLens collector.
/// </summary>
public sealed class CollectorExportStatus
{
    public long SentBatches { get; set; }
    public long DroppedBatches { get; set; }
    public int QueuedBatches { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    public string LastError { get; set; } = string.Empty;
}

/// <summary>
/// Forwards masked telemetry to a central RuntimeLens collector from a dedicated worker. A slow or unavailable collector
/// only affects its own bounded queue: neither the application nor local storage waits for it.
/// </summary>
internal sealed class CollectorExporter : IAsyncDisposable
{
    private const int MaxRejectedAttempts = 6;
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(3);

    private readonly CollectorExportOptions _options;
    private readonly HttpClient _httpClient;
    private readonly int _maxItemsPerBatch;
    private readonly LinkedList<TelemetryIngestBatch> _queue = new();
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;
    private bool _compress;
    private long _sent;
    private long _dropped;
    private DateTime? _lastSuccessUtc;
    private string _lastError = string.Empty;

    public CollectorExporter(CollectorExportOptions options, HttpMessageHandler? handler = null, int maxItemsPerBatch = 128)
    {
        _options = options;
        _maxItemsPerBatch = Math.Max(1, maxItemsPerBatch);
        _compress = options.Compress;
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        _httpClient.Timeout = options.Timeout;

        var restoreFlow = !ExecutionContext.IsFlowSuppressed();
        if (restoreFlow) ExecutionContext.SuppressFlow();
        try
        {
            _worker = Task.Run(ProcessAsync);
        }
        finally
        {
            if (restoreFlow) ExecutionContext.RestoreFlow();
        }
    }

    public void Enqueue(TelemetryBatch batch, RuntimeLensOptions options)
    {
        if (batch.TotalCount == 0) return;

        lock (_queue)
        {
            Append(new TelemetryIngestBatch
            {
                ServiceName = options.ServiceName,
                Environment = options.Environment,
                InstanceId = options.InstanceId,
                Traces = new(batch.Traces),
                Logs = new(batch.Logs),
                Metrics = new(batch.Metrics),
                RuntimeSnapshots = new(batch.RuntimeSnapshots)
            });
        }

        _signal.Writer.TryWrite(true);
    }

    private void Append(TelemetryIngestBatch batch)
    {
        var count = CountItems(batch);
        if (count > _maxItemsPerBatch && Split(batch) is { } parts)
        {
            Append(parts.First);
            Append(parts.Second);
            return;
        }

        // Small batches waiting for the collector are merged, so the queue covers an outage by its number of items.
        if (_queue.Last?.Value is { } last && CountItems(last) + count <= _maxItemsPerBatch)
        {
            last.Traces.AddRange(batch.Traces);
            last.Logs.AddRange(batch.Logs);
            last.Metrics.AddRange(batch.Metrics);
            last.RuntimeSnapshots.AddRange(batch.RuntimeSnapshots);
            return;
        }

        if (_queue.Count >= Math.Max(1, _options.MaxQueuedBatches))
        {
            _queue.RemoveFirst();
            Interlocked.Increment(ref _dropped);
        }
        _queue.AddLast(batch);
    }

    private bool TryDequeue(out TelemetryIngestBatch batch)
    {
        lock (_queue)
        {
            batch = _queue.First?.Value!;
            if (batch is null) return false;
            _queue.RemoveFirst();
            return true;
        }
    }

    private int GetQueueLength()
    {
        lock (_queue) return _queue.Count;
    }

    private static int CountItems(TelemetryIngestBatch batch) => batch.Traces.Count + batch.Logs.Count + batch.Metrics.Count + batch.RuntimeSnapshots.Count;

    public CollectorExportStatus GetStatus() => new()
    {
        SentBatches = Interlocked.Read(ref _sent),
        DroppedBatches = Interlocked.Read(ref _dropped),
        QueuedBatches = GetQueueLength(),
        LastSuccessUtc = _lastSuccessUtc,
        LastError = _lastError
    };

    private async Task ProcessAsync()
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        try
        {
            while (await _signal.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                _signal.Reader.TryRead(out _);
                while (TryDequeue(out var batch))
                {
                    if (await SendWithRetryAsync(batch).ConfigureAwait(false)) Interlocked.Increment(ref _sent);
                    else Interlocked.Increment(ref _dropped);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown took longer than allowed
        }
    }

    private async Task<bool> SendWithRetryAsync(TelemetryIngestBatch batch)
    {
        var backoff = TimeSpan.FromMilliseconds(500);
        var rejections = 0;
        var compress = _compress;
        while (true)
        {
            try
            {
                using var response = await SendAsync(batch, compress).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    if (!compress) _compress = false;
                    _lastSuccessUtc = DateTime.UtcNow;
                    _lastError = string.Empty;
                    return true;
                }

                _lastError = $"The collector responded with HTTP {(int)response.StatusCode}.";
                if (compress && response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType)
                {
                    // Collectors before version 2.1 cannot read compressed batches. If this one can, the batch itself is the problem.
                    compress = false;
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
                {
                    return Split(batch) is { } parts &&
                        await SendWithRetryAsync(parts.First).ConfigureAwait(false) & await SendWithRetryAsync(parts.Second).ConfigureAwait(false);
                }

                // A collector which is restarting or overloaded gets the batch again; one which keeps failing on it does not.
                var status = (int)response.StatusCode;
                var isUnavailable = status is 408 or 429 or 502 or 503 or 504;
                if (!isUnavailable && (status < 500 || ++rejections >= MaxRejectedAttempts)) return false;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !_cts.IsCancellationRequested))
            {
                _lastError = ex is OperationCanceledException ? "The collector did not respond in time." : ex.Message;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The batch cannot be sent at all, for example because of a value that JSON does not support. Halving it isolates the
                // item, and the worker continues with everything else.
                _lastError = ex.Message;
                return Split(batch) is { } parts &&
                    await SendWithRetryAsync(parts.First).ConfigureAwait(false) & await SendWithRetryAsync(parts.Second).ConfigureAwait(false);
            }

            await Task.Delay(backoff, _cts.Token).ConfigureAwait(false);
            backoff = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, backoff.Ticks * 2));
        }
    }

    private async Task<HttpResponseMessage> SendAsync(TelemetryIngestBatch batch, bool compress)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(batch, RuntimeLensJsonContext.Default.TelemetryIngestBatch);
        if (compress)
        {
            using var buffer = new MemoryStream(payload.Length / 4);
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            {
                gzip.Write(payload, 0, payload.Length);
            }
            payload = buffer.ToArray();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _options.Endpoint) { Content = new ByteArrayContent(payload) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (compress) request.Content.Headers.ContentEncoding.Add("gzip");
        if (!string.IsNullOrEmpty(_options.ApiKey)) request.Headers.TryAddWithoutValidation(_options.ApiKeyHeaderName, _options.ApiKey);
        return await _httpClient.SendAsync(request, _cts.Token).ConfigureAwait(false);
    }

    private static (TelemetryIngestBatch First, TelemetryIngestBatch Second)? Split(TelemetryIngestBatch batch)
    {
        if (CountItems(batch) < 2) return null;
        return (Part(false), Part(true));

        TelemetryIngestBatch Part(bool second) => new()
        {
            ServiceName = batch.ServiceName,
            Environment = batch.Environment,
            InstanceId = batch.InstanceId,
            TenantId = batch.TenantId,
            Traces = Half(batch.Traces, second),
            Logs = Half(batch.Logs, second),
            Metrics = Half(batch.Metrics, second),
            RuntimeSnapshots = Half(batch.RuntimeSnapshots, second)
        };

        static List<T> Half<T>(List<T> items, bool second)
        {
            var middle = (items.Count + 1) / 2;
            return second ? items.GetRange(middle, items.Count - middle) : items.GetRange(0, middle);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _signal.Writer.TryComplete();
        if (await Task.WhenAny(_worker, Task.Delay(ShutdownTimeout)).ConfigureAwait(false) != _worker) _cts.Cancel();
        try
        {
            await _worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _httpClient.Dispose();
        _cts.Dispose();
    }
}
