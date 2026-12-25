using System.Collections.Concurrent;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;

namespace RuntimeLens.Metrics;

/// <summary>
/// Thread-safe custom metrics registry supporting Counter, Gauge, and Histogram instruments. Measurements are aggregated in
/// memory per series and emitted periodically, so recording a value costs a few atomic operations regardless of traffic.
/// </summary>
public sealed class MetricsRegistry : IMetricsRegistry
{
    private static readonly Dictionary<string, string> EmptyTags = new(StringComparer.OrdinalIgnoreCase);
    private static readonly KeyValuePair<string, string>[] OverflowTags = { new("__overflow", "true") };

    private readonly RuntimeLensOptions _options;
    private readonly IDataMasker _masker;
    private readonly Action<MetricPoint>? _emitCallback;
    private readonly ConcurrentDictionary<string, Instrument> _counters = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Instrument> _gauges = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Instrument> _histograms = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _flushLock = new();
    private int _seriesCount;

    public MetricsRegistry(RuntimeLensOptions? options = null, IDataMasker? masker = null, Action<MetricPoint>? emitCallback = null)
    {
        _options = options ?? new RuntimeLensOptions();
        _masker = masker ?? new Security.SensitiveDataMasker(_options.Masking);
        _emitCallback = emitCallback;
    }

    public ICounter Counter(string name, string unit = "") => GetInstrument(_counters, name, unit, MetricType.Counter);

    public IGauge Gauge(string name, string unit = "") => GetInstrument(_gauges, name, unit, MetricType.Gauge);

    public IHistogram Histogram(string name, string unit = "") => GetInstrument(_histograms, name, unit, MetricType.Histogram);

    /// <summary>
    /// Returns the current value of every series without resetting any aggregation window.
    /// </summary>
    public IReadOnlyList<MetricPoint> GetLatestSnapshots()
    {
        var now = DateTime.UtcNow;
        var points = new List<MetricPoint>();
        foreach (var instrument in AllInstruments())
        {
            foreach (var series in instrument.Series)
            {
                if (series.TryRead(now, reset: false, out var point)) points.Add(point);
            }
        }

        points.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return points;
    }

    /// <summary>
    /// Emits one point for every series that changed since the previous call.
    /// </summary>
    internal void Flush()
    {
        if (_emitCallback is null) return;

        lock (_flushLock)
        {
            var now = DateTime.UtcNow;
            foreach (var instrument in AllInstruments())
            {
                foreach (var series in instrument.Series)
                {
                    if (series.TryRead(now, reset: true, out var point)) _emitCallback(point);
                }
            }
        }
    }

    private IEnumerable<Instrument> AllInstruments()
    {
        foreach (var pair in _counters) yield return pair.Value;
        foreach (var pair in _gauges) yield return pair.Value;
        foreach (var pair in _histograms) yield return pair.Value;
    }

    private Instrument GetInstrument(ConcurrentDictionary<string, Instrument> map, string name, string unit, MetricType type)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Metric name cannot be null or whitespace.", nameof(name));

        if (map.TryGetValue(name, out var existing)) return existing;

        var normalized = name.Trim();
        return map.GetOrAdd(normalized, n => new Instrument(this, n, unit ?? string.Empty, type));
    }

    private sealed class Instrument : ICounter, IGauge, IHistogram
    {
        private readonly MetricsRegistry _registry;
        private readonly MetricType _type;
        private readonly ConcurrentDictionary<TagSet, Series> _tagged = new();
        private Series? _untagged;

        public Instrument(MetricsRegistry registry, string name, string unit, MetricType type)
        {
            _registry = registry;
            _type = type;
            Name = name;
            Unit = unit;
        }

        public string Name { get; }
        public string Unit { get; }

        public IEnumerable<Series> Series
        {
            get
            {
                if (Volatile.Read(ref _untagged) is { } untagged) yield return untagged;
                foreach (var pair in _tagged) yield return pair.Value;
            }
        }

        public void Increment(double delta = 1.0, params KeyValuePair<string, string>[] tags)
        {
            if (delta >= 0) Record(delta, tags);
        }

        public void Set(double value, params KeyValuePair<string, string>[] tags) => Record(value, tags);

        void IHistogram.Record(double value, params KeyValuePair<string, string>[] tags) => Record(value, tags);

        private void Record(double value, KeyValuePair<string, string>[]? tags)
        {
            if (!_registry._options.EnableMetrics || double.IsNaN(value) || double.IsInfinity(value)) return;
            GetSeries(tags).Record(value);
        }

        private Series GetSeries(KeyValuePair<string, string>[]? tags)
        {
            if (tags is null || tags.Length == 0)
            {
                var untagged = Volatile.Read(ref _untagged);
                if (untagged != null) return untagged;

                var created = new Series(_registry, this, _type, EmptyTags);
                var winner = Interlocked.CompareExchange(ref _untagged, created, null);
                if (winner is null) Interlocked.Increment(ref _registry._seriesCount);
                return winner ?? created;
            }

            var key = new TagSet(tags);
            if (_tagged.TryGetValue(key, out var existing)) return existing;

            if (Volatile.Read(ref _registry._seriesCount) >= Math.Max(10, _registry._options.Performance.MaxMetricCardinality))
            {
                // Collapse further tag combinations into one overflow series to keep memory bounded.
                var overflow = new TagSet(OverflowTags);
                return _tagged.GetOrAdd(overflow, _ => new Series(_registry, this, _type, ToDictionary(OverflowTags)));
            }

            // Copy the tags: callers may reuse the array.
            var owned = new TagSet((KeyValuePair<string, string>[])tags.Clone());
            var series = new Series(_registry, this, _type, ToDictionary(owned.Tags));
            var added = _tagged.GetOrAdd(owned, series);
            if (ReferenceEquals(added, series)) Interlocked.Increment(ref _registry._seriesCount);
            return added;
        }

        private Dictionary<string, string> ToDictionary(KeyValuePair<string, string>[] tags)
        {
            var result = new Dictionary<string, string>(tags.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var tag in tags)
            {
                if (!string.IsNullOrWhiteSpace(tag.Key)) result[tag.Key] = _registry._masker.MaskKeyValue(tag.Key, tag.Value);
            }
            return result;
        }
    }

    /// <summary>
    /// Structural key over a tag array. Tags are compared in the order supplied by the caller.
    /// </summary>
    private readonly struct TagSet : IEquatable<TagSet>
    {
        private readonly int _hash;

        public TagSet(KeyValuePair<string, string>[] tags)
        {
            Tags = tags;
            var hash = 17;
            foreach (var tag in tags)
            {
                hash = unchecked((hash * 31) + (tag.Key?.GetHashCode() ?? 0));
                hash = unchecked((hash * 31) + (tag.Value?.GetHashCode() ?? 0));
            }
            _hash = hash;
        }

        public KeyValuePair<string, string>[] Tags { get; }

        public bool Equals(TagSet other)
        {
            if (_hash != other._hash || Tags.Length != other.Tags.Length) return false;
            for (var i = 0; i < Tags.Length; i++)
            {
                if (!string.Equals(Tags[i].Key, other.Tags[i].Key, StringComparison.Ordinal) ||
                    !string.Equals(Tags[i].Value, other.Tags[i].Value, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is TagSet other && Equals(other);

        public override int GetHashCode() => _hash;
    }

    private sealed class Series
    {
        private readonly MetricsRegistry _registry;
        private readonly Instrument _instrument;
        private readonly MetricType _type;
        private readonly Dictionary<string, string> _tags;

        // Histogram windows are short critical sections; counters and gauges are lock-free.
        private readonly object? _windowLock;
        private LatencyHistogram? _window;
        private double _sum;
        private double _max;
        private MetricPoint? _lastWindow;

        private double _value;
        private int _changed;

        public Series(MetricsRegistry registry, Instrument instrument, MetricType type, Dictionary<string, string> tags)
        {
            _registry = registry;
            _instrument = instrument;
            _type = type;
            _tags = tags;
            if (type == MetricType.Histogram) _windowLock = new object();
        }

        public void Record(double value)
        {
            if (_type == MetricType.Histogram)
            {
                lock (_windowLock!)
                {
                    _window ??= new LatencyHistogram();
                    _max = _window.Count == 0 ? value : Math.Max(_max, value);
                    _window.Record(value);
                    _sum += value;
                }
            }
            else if (_type == MetricType.Counter)
            {
                double current;
                do
                {
                    current = Volatile.Read(ref _value);
                }
                while (Interlocked.CompareExchange(ref _value, current + value, current) != current);
            }
            else
            {
                Volatile.Write(ref _value, value);
            }

            if (Volatile.Read(ref _changed) == 0) Volatile.Write(ref _changed, 1);
        }

        public bool TryRead(DateTime nowUtc, bool reset, out MetricPoint point)
        {
            point = null!;
            if (reset && Interlocked.Exchange(ref _changed, 0) == 0) return false;

            if (_type != MetricType.Histogram)
            {
                point = CreatePoint(nowUtc, Volatile.Read(ref _value));
                return true;
            }

            lock (_windowLock!)
            {
                if (_window is null || _window.Count == 0)
                {
                    if (reset || _lastWindow is null) return false;
                    point = _lastWindow;
                    return true;
                }

                point = CreatePoint(nowUtc, _sum / _window.Count);
                point.Count = _window.Count;
                point.Max = _max;
                point.P95 = Math.Min(_max, _window.Percentile(95));

                if (reset)
                {
                    _lastWindow = point;
                    _window = null;
                    _sum = 0;
                    _max = 0;
                }
                return true;
            }
        }

        private MetricPoint CreatePoint(DateTime nowUtc, double value) => new()
        {
            TimestampUtc = nowUtc,
            Name = _instrument.Name,
            Type = _type,
            Value = value,
            Unit = _instrument.Unit,
            ServiceName = _registry._options.ServiceName,
            Environment = _registry._options.Environment,
            InstanceId = _registry._options.InstanceId,
            Tags = _tags
        };
    }
}
