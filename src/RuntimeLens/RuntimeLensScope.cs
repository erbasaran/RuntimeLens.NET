using System.Diagnostics;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Utils;

namespace RuntimeLens;

/// <summary>
/// High-performance scope for capturing method execution duration, memory allocation, and GC telemetry.
/// </summary>
public sealed class RuntimeLensScope : ISpanScope
{
    private readonly RuntimeLensEngine _engine;
    private readonly RuntimeLensScope? _parentScope;
    private readonly Stopwatch _stopwatch;
    private readonly long _initialMemory;
    private readonly int _gen0Initial;
    private readonly int _gen1Initial;
    private readonly int _gen2Initial;
    private bool _isDisposed;

    public string TraceId { get; }
    public string SpanId { get; }
    public string ParentSpanId { get; }
    public string OperationName { get; }
    public string Category { get; }
    public DateTime StartTimestampUtc { get; }

    public TraceSnapshot Snapshot { get; }

    public RuntimeLensScope(RuntimeLensEngine engine, string operationName, string category = "Custom", string? traceId = null, string? parentSpanId = null, RuntimeLensScope? parentScope = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _parentScope = parentScope;
        OperationName = operationName ?? "Span";
        Category = category;
        
        TraceId = traceId ?? Guid.NewGuid().ToString("N");
        SpanId = Guid.NewGuid().ToString("N");
        ParentSpanId = parentSpanId ?? string.Empty;
        StartTimestampUtc = DateTime.UtcNow;

        Snapshot = new TraceSnapshot
        {
            TraceId = TraceId,
            SpanId = SpanId,
            ParentSpanId = ParentSpanId,
            OperationName = OperationName,
            Category = Category,
            StartTimestampUtc = StartTimestampUtc,
            ThreadId = Environment.CurrentManagedThreadId,
            ThreadName = Thread.CurrentThread.Name ?? string.Empty,
            CallTree = new CallTreeNode
            {
                OperationName = OperationName,
                Component = Category,
                StartTimestampUtc = StartTimestampUtc
            }
        };

        _gen0Initial = GC.CollectionCount(0);
        _gen1Initial = GC.CollectionCount(1);
        _gen2Initial = GC.CollectionCount(2);
        _initialMemory = RuntimeHelper.GetAllocatedBytesForCurrentThread();
        _stopwatch = Stopwatch.StartNew();
    }

    public void AddTag(string key, string value)
    {
        Snapshot.Tags.Add(new DiagnosticTag(key, value));
    }

    public void RecordMetric(string name, double value, string unit = "")
    {
        Snapshot.Metrics.Add(new DiagnosticMetric
        {
            Name = name,
            Value = value,
            Unit = unit
        });
    }

    public void TrackException(Exception exception)
    {
        if (exception is not null)
        {
            Snapshot.Exception = DiagnosticExceptionInfo.FromException(exception);
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _stopwatch.Stop();
        long currentMemory = RuntimeHelper.GetAllocatedBytesForCurrentThread();

        Snapshot.DurationMs = _stopwatch.Elapsed.TotalMilliseconds;
        Snapshot.MemoryAllocatedBytes = Math.Max(0, currentMemory - _initialMemory);
        Snapshot.Gen0Collections = Math.Max(0, GC.CollectionCount(0) - _gen0Initial);
        Snapshot.Gen1Collections = Math.Max(0, GC.CollectionCount(1) - _gen1Initial);
        Snapshot.Gen2Collections = Math.Max(0, GC.CollectionCount(2) - _gen2Initial);

        Snapshot.CallTree.DurationMs = Snapshot.DurationMs;
        Snapshot.CallTree.MemoryAllocatedBytes = Snapshot.MemoryAllocatedBytes;

        _engine.CaptureSnapshot(Snapshot);
        _engine.RestoreActiveScope(_parentScope);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }
}
