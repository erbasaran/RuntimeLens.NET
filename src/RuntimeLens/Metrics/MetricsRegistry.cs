using System.Collections.Concurrent;
using System.Text;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;

namespace RuntimeLens.Metrics;

/// <summary>
/// Thread-safe custom metrics registry supporting Counter, Gauge, and Histogram instruments
/// with bounded series cardinality and automatic sensitive tag masking.
/// </summary>
public sealed class MetricsRegistry : IMetricsRegistry
{
    private static readonly Dictionary<string, string> EmptyTags = new(StringComparer.OrdinalIgnoreCase);
    private readonly RuntimeLensOptions _options;
    private readonly IDataMasker _masker;
    private readonly Action<MetricPoint>? _emitCallback;
    private readonly ConcurrentDictionary<string, CounterInstrument> _counters = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, GaugeInstrument> _gauges = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, HistogramInstrument> _histograms = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MetricPoint> _latestBySeries = new(StringComparer.OrdinalIgnoreCase);
    private int _cardinalityCount;

    public MetricsRegistry(RuntimeLensOptions? options = null, IDataMasker? masker = null, Action<MetricPoint>? emitCallback = null)
    {
        _options = options ?? new RuntimeLensOptions();
        _masker = masker ?? new Security.SensitiveDataMasker(_options.Masking);
        _emitCallback = emitCallback;
    }

    public ICounter Counter(string name, string unit = "")
    {
        var key = NormalizeName(name);
        if (_counters.TryGetValue(key, out var existing))
            return existing;
        return _counters.GetOrAdd(key, n => new CounterInstrument(this, n, unit ?? string.Empty));
    }

    public IGauge Gauge(string name, string unit = "")
    {
        var key = NormalizeName(name);
        if (_gauges.TryGetValue(key, out var existing))
            return existing;
        return _gauges.GetOrAdd(key, n => new GaugeInstrument(this, n, unit ?? string.Empty));
    }

    public IHistogram Histogram(string name, string unit = "")
    {
        var key = NormalizeName(name);
        if (_histograms.TryGetValue(key, out var existing))
            return existing;
        return _histograms.GetOrAdd(key, n => new HistogramInstrument(this, n, unit ?? string.Empty));
    }

    public IReadOnlyList<MetricPoint> GetLatestSnapshots()
    {
        return _latestBySeries.Values.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal void Emit(string name, MetricType type, double value, string unit, KeyValuePair<string, string>[]? tags, bool accumulateCounter = false)
    {
        if (!_options.EnableMetrics || double.IsNaN(value) || double.IsInfinity(value))
            return;

        Dictionary<string, string> sanitizedTags;
        if (tags != null && tags.Length > 0)
        {
            sanitizedTags = new Dictionary<string, string>(tags.Length, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < tags.Length; i++)
            {
                var kv = tags[i];
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                sanitizedTags[kv.Key] = _masker.MaskKeyValue(kv.Key, kv.Value);
            }
        }
        else
        {
            sanitizedTags = EmptyTags;
        }

        var seriesKey = BuildSeriesKey(name, sanitizedTags);
        var maxCardinality = Math.Max(10, _options.Performance.MaxMetricCardinality);

        if (!_latestBySeries.ContainsKey(seriesKey))
        {
            if (Interlocked.Increment(ref _cardinalityCount) > maxCardinality)
            {
                Interlocked.Decrement(ref _cardinalityCount);
                // Fallback to untagged rollup series to avoid cardinality explosion
                sanitizedTags = new Dictionary<string, string>(1, StringComparer.OrdinalIgnoreCase)
                {
                    ["__overflow"] = "true"
                };
                seriesKey = name + "|__overflow=true";
            }
        }

        var effectiveValue = value;
        if (accumulateCounter && _latestBySeries.TryGetValue(seriesKey, out var existing))
        {
            effectiveValue = existing.Value + value;
        }

        var point = new MetricPoint
        {
            TimestampUtc = DateTime.UtcNow,
            Name = name,
            Type = type,
            Value = effectiveValue,
            Unit = unit,
            ServiceName = _options.ServiceName,
            Environment = _options.Environment,
            InstanceId = _options.InstanceId,
            Tags = sanitizedTags
        };

        _latestBySeries[seriesKey] = point;
        _emitCallback?.Invoke(point);
    }

    private static string NormalizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Metric name cannot be null or whitespace.", nameof(name));
        return name.Trim();
    }

    private static string BuildSeriesKey(string name, Dictionary<string, string> tags)
    {
        if (tags.Count == 0) return name;

        var sb = new StringBuilder(name);
        foreach (var kv in tags.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append('|').Append(kv.Key).Append('=').Append(kv.Value);
        }
        return sb.ToString();
    }

    private sealed class CounterInstrument : ICounter
    {
        private readonly MetricsRegistry _registry;
        public string Name { get; }
        public string Unit { get; }

        public CounterInstrument(MetricsRegistry registry, string name, string unit)
        {
            _registry = registry;
            Name = name;
            Unit = unit;
        }

        public void Increment(double delta = 1.0, params KeyValuePair<string, string>[] tags)
        {
            if (delta < 0) return;
            _registry.Emit(Name, MetricType.Counter, delta, Unit, tags, accumulateCounter: true);
        }
    }

    private sealed class GaugeInstrument : IGauge
    {
        private readonly MetricsRegistry _registry;
        public string Name { get; }
        public string Unit { get; }

        public GaugeInstrument(MetricsRegistry registry, string name, string unit)
        {
            _registry = registry;
            Name = name;
            Unit = unit;
        }

        public void Set(double value, params KeyValuePair<string, string>[] tags)
        {
            _registry.Emit(Name, MetricType.Gauge, value, Unit, tags, accumulateCounter: false);
        }
    }

    private sealed class HistogramInstrument : IHistogram
    {
        private readonly MetricsRegistry _registry;
        public string Name { get; }
        public string Unit { get; }

        public HistogramInstrument(MetricsRegistry registry, string name, string unit)
        {
            _registry = registry;
            Name = name;
            Unit = unit;
        }

        public void Record(double value, params KeyValuePair<string, string>[] tags)
        {
            _registry.Emit(Name, MetricType.Histogram, value, Unit, tags, accumulateCounter: false);
        }
    }
}
