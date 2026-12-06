using System.Threading.Channels;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Options;
using RuntimeLens.Storage;
using RuntimeLens.Utils;

namespace RuntimeLens;

/// <summary>
/// Core high-performance diagnostic runtime engine processing telemetry using non-blocking channels.
/// </summary>
public sealed class RuntimeLensEngine : IRuntimeLens, IAsyncDisposable
{
    private readonly Channel<TraceSnapshot> _channel;
    private readonly IStorageProvider _storageProvider;
    private readonly IRuntimeAnalysisEngine _analysisEngine;
    private readonly RuntimeLensOptions _options;
    private readonly List<IPlugin> _plugins = new();
    private readonly Task _processingTask;
    private readonly CancellationTokenSource _cts = new();

    private static readonly AsyncLocal<RuntimeLensScope?> _activeScope = new();

    public IStorageProvider Storage => _storageProvider;
    public IRuntimeAnalysisEngine Analysis => _analysisEngine;
    public RuntimeLensOptions Options => _options;

    public RuntimeLensEngine(IOptions<RuntimeLensOptions> options, IStorageProvider? storageProvider = null, IRuntimeAnalysisEngine? analysisEngine = null)
    {
        _options = options?.Value ?? new RuntimeLensOptions();
        _storageProvider = storageProvider ?? (_options.Storage.Mode == StorageMode.File
            ? new FileStorageProvider(_options.Storage)
            : new InMemoryStorageProvider(_options.Storage));
        _analysisEngine = analysisEngine ?? new RuntimeAnalysisEngine(_options.Filters.SlowRequestThresholdMs);

        // Bounded channel with DropOldest for predictable memory usage
        _channel = Channel.CreateBounded<TraceSnapshot>(new BoundedChannelOptions(10000)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        _processingTask = Task.Run(ProcessQueueAsync);
    }

    public ISpanScope StartScope(string operationName, string category = "Custom")
    {
        var parentScope = _activeScope.Value;
        var scope = new RuntimeLensScope(this, operationName, category, parentScope?.TraceId, parentScope?.SpanId, parentScope);
        
        if (parentScope != null)
        {
            parentScope.Snapshot.CallTree.Children.Add(scope.Snapshot.CallTree);
        }

        _activeScope.Value = scope;
        return scope;
    }

    public void RestoreActiveScope(RuntimeLensScope? parentScope)
    {
        _activeScope.Value = parentScope;
    }

    public void TrackException(Exception exception)
    {
        _activeScope.Value?.TrackException(exception);
    }

    public void AddTag(string key, string value)
    {
        _activeScope.Value?.AddTag(key, value);
    }

    public void RecordMetric(string name, double value, string unit = "")
    {
        _activeScope.Value?.RecordMetric(name, value, unit);
    }

    public void RecordLog(string message)
    {
        _activeScope.Value?.Snapshot.Logs.Add(message);
    }

    public void CaptureSnapshot(TraceSnapshot snapshot)
    {
        if (snapshot is null) return;

        // Apply namespace filter
        if (_options.Filters.IgnoredNamespaces.Count > 0 &&
            !string.IsNullOrEmpty(snapshot.OperationName) &&
            _options.Filters.IgnoredNamespaces.Any(ns => snapshot.OperationName.StartsWith(ns, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        // Apply sampling strategy
        if (_options.Sampling.Rate < 1.0 && RuntimeHelper.GetRandomDouble() > _options.Sampling.Rate)
        {
            return;
        }

        _channel.Writer.TryWrite(snapshot);
    }

    public void RegisterPlugin(IPlugin plugin)
    {
        if (plugin is not null)
        {
            _plugins.Add(plugin);
        }
    }

    private async Task ProcessQueueAsync()
    {
        var reader = _channel.Reader;

        while (await reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
        {
            while (reader.TryRead(out var snapshot))
            {
                try
                {
                    // 1. Analyze for diagnostics & alerts
                    _analysisEngine.Analyze(snapshot);

                    // 2. Persist to storage
                    await _storageProvider.StoreAsync(snapshot, _cts.Token).ConfigureAwait(false);

                    // 3. Notify plugins
                    foreach (var plugin in _plugins)
                    {
                        await plugin.OnTraceCapturedAsync(snapshot, _cts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Swallowing processing failures to ensure zero user application crash impact
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        _cts.Cancel();

        try
        {
            await _processingTask.ConfigureAwait(false);
        }
        catch
        {
            // Shutdown cleanup
        }

        _cts.Dispose();
    }
}
