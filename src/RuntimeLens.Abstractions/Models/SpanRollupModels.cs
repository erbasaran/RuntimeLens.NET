using System.Globalization;
using System.Text;

namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Mergeable log-scale latency histogram with a bounded relative error of about 5%, used to compute percentiles
/// from pre-aggregated telemetry without reading individual spans. Only the populated bucket range is allocated.
/// </summary>
public sealed class LatencyHistogram
{
    /// <summary>Number of logarithmic buckets, covering 0.01 ms to several hours.</summary>
    public const int BucketCount = 256;

    private const double MinimumMs = 0.01;
    private const double Growth = 1.1;
    private static readonly double InverseLogGrowth = 1.0 / Math.Log(Growth);
    private static readonly double[] UpperBounds = CreateUpperBounds();

    private long[] _buckets = Array.Empty<long>();
    private int _offset;

    /// <summary>Total number of recorded values.</summary>
    public long Count { get; private set; }

    private static double[] CreateUpperBounds()
    {
        var bounds = new double[BucketCount];
        for (var i = 0; i < BucketCount; i++) bounds[i] = MinimumMs * Math.Pow(Growth, i);
        return bounds;
    }

    public static int GetBucketIndex(double durationMs)
    {
        if (!(durationMs > MinimumMs)) return 0;
        var index = (int)Math.Ceiling(Math.Log(durationMs / MinimumMs) * InverseLogGrowth);
        return index >= BucketCount ? BucketCount - 1 : index;
    }

    public static double GetBucketUpperBound(int index)
        => UpperBounds[Math.Max(0, Math.Min(BucketCount - 1, index))];

    public void Record(double durationMs, long count = 1)
    {
        if (count > 0) AddToBucket(GetBucketIndex(durationMs), count);
    }

    public void Merge(LatencyHistogram? other)
    {
        if (other is null || other.Count == 0) return;
        EnsureRange(other._offset, other._offset + other._buckets.Length - 1);
        var shift = other._offset - _offset;
        for (var i = 0; i < other._buckets.Length; i++)
        {
            _buckets[i + shift] += other._buckets[i];
        }
        Count += other.Count;
    }

    /// <summary>
    /// Returns the approximate value at the given percentile (0-100) using linear interpolation inside the matching bucket.
    /// </summary>
    public double Percentile(double percentile)
    {
        if (Count == 0) return 0.0;
        var rank = Math.Max(0.0, Math.Min(100.0, percentile)) / 100.0 * Count;
        double cumulative = 0;
        var last = 0;

        for (var i = 0; i < _buckets.Length; i++)
        {
            var inBucket = _buckets[i];
            if (inBucket == 0) continue;
            last = i + _offset;

            if (cumulative + inBucket >= rank)
            {
                var fraction = Math.Max(0.0, Math.Min(1.0, (rank - cumulative) / inBucket));
                var lower = LowerBound(last);
                return lower + ((UpperBounds[last] - lower) * fraction);
            }

            cumulative += inBucket;
        }

        return UpperBounds[last];
    }

    /// <summary>
    /// Returns the approximate number of recorded values greater than <paramref name="thresholdMs"/>.
    /// </summary>
    public long CountAbove(double thresholdMs)
    {
        if (Count == 0) return 0;
        var threshold = GetBucketIndex(thresholdMs);
        long total = 0;

        for (var i = 0; i < _buckets.Length; i++)
        {
            var index = i + _offset;
            if (index > threshold)
            {
                total += _buckets[i];
            }
            else if (index == threshold)
            {
                var lower = LowerBound(index);
                var width = UpperBounds[index] - lower;
                var fractionAbove = width > 0 ? Math.Max(0.0, Math.Min(1.0, (UpperBounds[index] - thresholdMs) / width)) : 0.0;
                total += (long)Math.Round(_buckets[i] * fractionAbove);
            }
        }

        return total;
    }

    /// <summary>
    /// Returns the approximate number of values in the half-open interval (<paramref name="fromMs"/>, <paramref name="toMs"/>].
    /// </summary>
    public long CountBetween(double fromMs, double toMs)
        => Math.Max(0, (fromMs <= 0 ? Count : CountAbove(fromMs)) - (double.IsPositiveInfinity(toMs) ? 0 : CountAbove(toMs)));

    /// <summary>
    /// Serializes non-empty buckets into a compact, portable text representation.
    /// </summary>
    public string Encode()
    {
        if (Count == 0) return string.Empty;
        var sb = new StringBuilder(64);
        for (var i = 0; i < _buckets.Length; i++)
        {
            if (_buckets[i] == 0) continue;
            if (sb.Length > 0) sb.Append(',');
            sb.Append((i + _offset).ToString(CultureInfo.InvariantCulture)).Append(':').Append(_buckets[i].ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Adds buckets previously produced by <see cref="Encode"/>. Malformed segments are ignored.
    /// </summary>
    public void MergeEncoded(string? encoded)
    {
        if (string.IsNullOrEmpty(encoded)) return;

        var index = 0;
        long value = 0;
        var readingCount = false;
        var hasDigits = false;

        for (var i = 0; i <= encoded!.Length; i++)
        {
            var c = i < encoded.Length ? encoded[i] : ',';
            if (c >= '0' && c <= '9')
            {
                value = (value * 10) + (c - '0');
                hasDigits = true;
            }
            else if (c == ':' && hasDigits)
            {
                index = value > int.MaxValue ? BucketCount : (int)value;
                value = 0;
                hasDigits = false;
                readingCount = true;
            }
            else
            {
                if (c == ',' && readingCount && hasDigits && index < BucketCount && value > 0)
                {
                    AddToBucket(index, value);
                }
                value = 0;
                hasDigits = false;
                readingCount = false;
            }
        }
    }

    private static double LowerBound(int index) => index == 0 ? 0.0 : UpperBounds[index - 1];

    private void AddToBucket(int index, long count)
    {
        EnsureRange(index, index);
        _buckets[index - _offset] += count;
        Count += count;
    }

    private void EnsureRange(int from, int to)
    {
        if (_buckets.Length == 0)
        {
            _offset = from;
            _buckets = new long[to - from + 1];
            return;
        }

        var currentEnd = _offset + _buckets.Length - 1;
        if (from >= _offset && to <= currentEnd) return;

        // Grow with slack so that a burst of new latencies does not reallocate repeatedly.
        var newOffset = from < _offset ? Math.Max(0, from - 4) : _offset;
        var newEnd = to > currentEnd ? Math.Min(BucketCount - 1, to + 4) : currentEnd;
        var grown = new long[newEnd - newOffset + 1];
        Array.Copy(_buckets, 0, grown, _offset - newOffset, _buckets.Length);
        _buckets = grown;
        _offset = newOffset;
    }
}

/// <summary>
/// Pre-aggregated span statistics for one combination of dimensions within a fixed time bucket.
/// </summary>
public sealed class SpanRollup
{
    /// <summary>Unique row identifier. Writers replace rows by identifier, which makes persistence retries idempotent.</summary>
    public string Id { get; set; } = string.Empty;
    public DateTime BucketUtc { get; set; }
    public int ResolutionSeconds { get; set; }

    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public bool IsEntry { get; set; }
    public TelemetrySpanKind Kind { get; set; }
    public string Category { get; set; } = string.Empty;

    /// <summary>Low-cardinality operation: route template, SQL operation, Redis command, or scope name.</summary>
    public string Name { get; set; } = string.Empty;

    public string DependencyType { get; set; } = string.Empty;
    public string DependencySystem { get; set; } = string.Empty;
    public string DependencyTarget { get; set; } = string.Empty;
    public string DependencyName { get; set; } = string.Empty;

    public int StatusCode { get; set; }
    public string ErrorType { get; set; } = string.Empty;

    public long Count { get; set; }
    public long ErrorCount { get; set; }
    public double SumDurationMs { get; set; }
    public double MaxDurationMs { get; set; }
    public long SumMemoryBytes { get; set; }
    public LatencyHistogram Histogram { get; set; } = new();
}

/// <summary>
/// Filter for pre-aggregated span statistics.
/// </summary>
public sealed class SpanRollupQuery
{
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }

    /// <summary>
    /// Preferred bucket size in seconds. Stores pick the closest resolution they still retain for the requested range.
    /// </summary>
    public int ResolutionSeconds { get; set; } = 60;
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;

    /// <summary>When not <c>null</c>, only the listed services are returned. An empty list matches nothing.</summary>
    public IReadOnlyCollection<string>? AllowedServices { get; set; }
}

/// <summary>
/// Observed call relationship between two services, derived from parent/child spans that crossed a process boundary.
/// </summary>
public sealed class ServiceLink
{
    public string CallerService { get; set; } = string.Empty;
    public string CalleeService { get; set; } = string.Empty;

    /// <summary>Network address or broker destination used by the caller.</summary>
    public string Target { get; set; } = string.Empty;
    public TelemetrySpanKind CallerKind { get; set; }
}
