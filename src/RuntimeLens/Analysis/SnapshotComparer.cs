using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Analysis;

/// <summary>
/// Comparison result model contrasting two trace snapshots.
/// </summary>
public sealed class SnapshotComparisonResult
{
    public string BaseTraceId { get; set; } = string.Empty;
    public string TargetTraceId { get; set; } = string.Empty;
    public double DurationDeltaMs { get; set; }
    public double DurationChangePercentage { get; set; }
    public long MemoryDeltaBytes { get; set; }
    public double MemoryChangePercentage { get; set; }
    public int Gen0Delta { get; set; }
    public int Gen1Delta { get; set; }
    public int Gen2Delta { get; set; }
    public bool HasExceptionChange { get; set; }
}

/// <summary>
/// Utility for comparing performance metrics and allocations between two execution snapshots.
/// </summary>
public static class SnapshotComparer
{
    public static SnapshotComparisonResult Compare(TraceSnapshot baseSnapshot, TraceSnapshot targetSnapshot)
    {
        if (baseSnapshot is null || targetSnapshot is null)
        {
            throw new ArgumentNullException(baseSnapshot is null ? nameof(baseSnapshot) : nameof(targetSnapshot));
        }

        double durationDelta = targetSnapshot.DurationMs - baseSnapshot.DurationMs;
        double durationPct = baseSnapshot.DurationMs > 0 ? (durationDelta / baseSnapshot.DurationMs) * 100 : 0;

        long memoryDelta = targetSnapshot.MemoryAllocatedBytes - baseSnapshot.MemoryAllocatedBytes;
        double memoryPct = baseSnapshot.MemoryAllocatedBytes > 0 ? ((double)memoryDelta / baseSnapshot.MemoryAllocatedBytes) * 100 : 0;

        return new SnapshotComparisonResult
        {
            BaseTraceId = baseSnapshot.TraceId,
            TargetTraceId = targetSnapshot.TraceId,
            DurationDeltaMs = durationDelta,
            DurationChangePercentage = durationPct,
            MemoryDeltaBytes = memoryDelta,
            MemoryChangePercentage = memoryPct,
            Gen0Delta = targetSnapshot.Gen0Collections - baseSnapshot.Gen0Collections,
            Gen1Delta = targetSnapshot.Gen1Collections - baseSnapshot.Gen1Collections,
            Gen2Delta = targetSnapshot.Gen2Collections - baseSnapshot.Gen2Collections,
            HasExceptionChange = (baseSnapshot.Exception == null) != (targetSnapshot.Exception == null)
        };
    }
}
