using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;

namespace RuntimeLens.Metrics;

/// <summary>
/// Collects live .NET process and runtime telemetry: CPU usage %, Working Set, Managed Heap,
/// Allocation Rate, GC Gen 0/1/2/LOH/Pause %, ThreadPool stats, and FirstChance exception counts.
/// </summary>
public sealed class RuntimeMetricsCollector : IDisposable
{
    private readonly RuntimeLensOptions _options;
    /// <summary>
    /// CPU, allocation, and GC rates are deltas since the previous sample. Several consumers share one collector, so samples
    /// taken in quick succession return the same result instead of measuring a meaninglessly short window.
    /// </summary>
    private static readonly TimeSpan MinimumSampleWindow = TimeSpan.FromMilliseconds(900);

    private readonly DateTime _startedAtUtc;
    private readonly Process _process;
    private readonly object _sampleLock = new();

    private TimeSpan _lastCpuTime;
    private DateTime _lastSampleUtc;
    private RuntimeMetricsSnapshot? _latest;
#if NET6_0_OR_GREATER
    private long _lastTotalAllocatedBytes;
#endif
#if NET7_0_OR_GREATER
    private TimeSpan _lastGcPauseDuration;
#endif
    private long _exceptionCount;
    private bool _disposed;

    public RuntimeMetricsCollector(RuntimeLensOptions? options = null)
    {
        _options = options ?? new RuntimeLensOptions();
        _process = Process.GetCurrentProcess();
        _lastSampleUtc = DateTime.UtcNow;
        _startedAtUtc = _lastSampleUtc;

        try
        {
            _startedAtUtc = _process.StartTime.ToUniversalTime();
            _lastCpuTime = _process.TotalProcessorTime;
        }
        catch
        {
            // Sandboxed environments may restrict process inspection
        }

#if NET6_0_OR_GREATER
        _lastTotalAllocatedBytes = GC.GetTotalAllocatedBytes(precise: false);
#endif

#if NET7_0_OR_GREATER
        _lastGcPauseDuration = GC.GetTotalPauseDuration();
#endif

        AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;
    }

    public RuntimeMetricsSnapshot Collect()
    {
        lock (_sampleLock)
        {
            var nowUtc = DateTime.UtcNow;
            if (_latest != null && nowUtc >= _lastSampleUtc && nowUtc - _lastSampleUtc < MinimumSampleWindow)
            {
                return _latest;
            }
            var elapsedSeconds = Math.Max(0.001, (nowUtc - _lastSampleUtc).TotalSeconds);

            double cpuPercent = 0.0;
            long workingSet = Environment.WorkingSet;
            long privateBytes = 0;
            int processId = 0;
            string processName = string.Empty;

            try
            {
                _process.Refresh();
                var currentCpu = _process.TotalProcessorTime;
                var cpuUsedMs = (currentCpu - _lastCpuTime).TotalMilliseconds;
                var totalAvailableMs = elapsedSeconds * 1000.0 * Math.Max(1, Environment.ProcessorCount);
                cpuPercent = Math.Round(Math.Max(0.0, Math.Min(100.0, (cpuUsedMs / totalAvailableMs) * 100.0)), 2);
                _lastCpuTime = currentCpu;

                workingSet = _process.WorkingSet64;
                privateBytes = _process.PrivateMemorySize64;
                processId = _process.Id;
                processName = _process.ProcessName;
            }
            catch
            {
                // Sandboxed environments may restrict process inspection
            }

            double allocationRate = 0.0;
#if NET6_0_OR_GREATER
            var totalAlloc = GC.GetTotalAllocatedBytes(precise: false);
            var allocDelta = Math.Max(0, totalAlloc - _lastTotalAllocatedBytes);
            allocationRate = Math.Round(allocDelta / elapsedSeconds, 2);
            _lastTotalAllocatedBytes = totalAlloc;
#endif

            long lohBytes = 0;
            double gcPausePercent = 0.0;

#if NET6_0_OR_GREATER
            var gcInfo = GC.GetGCMemoryInfo();
            if (gcInfo.GenerationInfo.Length > 3)
            {
                lohBytes = gcInfo.GenerationInfo[3].SizeAfterBytes;
            }
#if !NET7_0_OR_GREATER
            gcPausePercent = Math.Round(gcInfo.PauseTimePercentage, 2);
#endif
#endif

#if NET7_0_OR_GREATER
            var currentPause = GC.GetTotalPauseDuration();
            var pauseDeltaMs = Math.Max(0.0, (currentPause - _lastGcPauseDuration).TotalMilliseconds);
            gcPausePercent = Math.Round(Math.Min(100.0, pauseDeltaMs / (elapsedSeconds * 1000.0) * 100.0), 2);
            _lastGcPauseDuration = currentPause;
#endif

            ThreadPool.GetMaxThreads(out var maxWorker, out var maxIocp);
            ThreadPool.GetAvailableThreads(out var availWorker, out var availIocp);
            var activeWorkers = Math.Max(0, maxWorker - availWorker);
            var activeIocp = Math.Max(0, maxIocp - availIocp);

#if NET6_0_OR_GREATER
            var pendingWorkItems = ThreadPool.PendingWorkItemCount;
#else
            var pendingWorkItems = 0L;
#endif

            _lastSampleUtc = nowUtc;

            return _latest = new RuntimeMetricsSnapshot
            {
                TimestampUtc = nowUtc,
                ServiceName = _options.ServiceName,
                Environment = _options.Environment,
                InstanceId = _options.InstanceId,
                CpuUsagePercent = cpuPercent,
                WorkingSetBytes = workingSet,
                PrivateMemoryBytes = privateBytes,
                ManagedHeapBytes = GC.GetTotalMemory(false),
                AllocationRateBytesPerSec = allocationRate,
                Gen0Collections = GC.CollectionCount(0),
                Gen1Collections = GC.CollectionCount(1),
                Gen2Collections = GC.CollectionCount(2),
                LohSizeBytes = lohBytes,
                GcPauseTimePercentage = gcPausePercent,
                ThreadPoolWorkerThreads = activeWorkers,
                ThreadPoolCompletionPortThreads = activeIocp,
                ThreadPoolQueueLength = pendingWorkItems,
                ExceptionCount = Interlocked.Read(ref _exceptionCount),
                UptimeSeconds = Math.Max(0, (long)(nowUtc - _startedAtUtc).TotalSeconds),
                FrameworkDescription = RuntimeInformation.FrameworkDescription,
                OsDescription = RuntimeInformation.OSDescription,
                ProcessorCount = Environment.ProcessorCount,
                ProcessId = processId,
                ProcessName = processName
            };
        }
    }

    private void OnFirstChanceException(object? sender, FirstChanceExceptionEventArgs e)
    {
        Interlocked.Increment(ref _exceptionCount);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppDomain.CurrentDomain.FirstChanceException -= OnFirstChanceException;
        _process.Dispose();
    }
}
