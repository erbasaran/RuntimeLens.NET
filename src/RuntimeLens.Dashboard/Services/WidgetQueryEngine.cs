using System.Globalization;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Dashboard.Analytics;
using RuntimeLens.Dashboard.Middleware;
using RuntimeLens.Metrics;
using RuntimeLens.Options;
using RuntimeLens.Storage;

namespace RuntimeLens.Dashboard.Services;

/// <summary>
/// Safe, strongly-typed server-side widget query execution engine powering all Dashboard Builder
/// widget types from real telemetry data with zero arbitrary query or SQL injection surface.
/// </summary>
/// <remarks>
/// Fixed captions are returned in English together with a <c>key</c> in the point metadata, which the user interface translates.
/// </remarks>
public sealed class WidgetQueryEngine
{
    private const int SeriesPoints = 60;
    private const int HeatmapColumns = 24;

    private static readonly (string Label, double From, double To)[] LatencyBuckets =
    [
        ("<10 ms", 0, 10),
        ("10–50 ms", 10, 50),
        ("50–100 ms", 50, 100),
        ("100–250 ms", 100, 250),
        ("250–500 ms", 250, 500),
        ("500 ms–1 s", 500, 1000),
        ("1–3 s", 1000, 3000),
        (">3 s", 3000, double.PositiveInfinity)
    ];

    private readonly IRuntimeLensStore _store;
    private readonly IRuntimeAnalysisEngine _analysis;
    private readonly RuntimeMetricsCollector? _runtimeCollector;
    private readonly RuntimeLensOptions _options;

    public WidgetQueryEngine(
        IRuntimeLensStore store,
        IRuntimeAnalysisEngine analysis,
        IOptions<RuntimeLensOptions> options,
        RuntimeMetricsCollector? runtimeCollector = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _analysis = analysis ?? throw new ArgumentNullException(nameof(analysis));
        _options = options?.Value ?? new RuntimeLensOptions();
        _runtimeCollector = runtimeCollector;
        Analytics = new TelemetryAnalytics(_store, _options);
    }

    internal TelemetryAnalytics Analytics { get; }

    private double SlowThresholdMs => _options.Filters.SlowRequestThresholdMs;

    public async ValueTask<WidgetQueryResult> ExecuteAsync(
        WidgetQueryRequest request,
        CancellationToken ct = default,
        HashSet<string>? allowedServices = null)
    {
        request ??= new WidgetQueryRequest();
        var limit = Math.Clamp(request.Limit, 1, 200);
        var service = request.ServiceName?.Trim() ?? string.Empty;
        var scope = new AnalyticsScope(ToUtc(request.FromUtc), ToUtc(request.ToUtc), service, request.Environment?.Trim() ?? string.Empty, request.InstanceId?.Trim() ?? string.Empty, allowedServices);

        if (scope.IsEmpty || (allowedServices != null && service.Length > 0 && !allowedServices.Contains(service)))
        {
            return new WidgetQueryResult { DataSource = request.DataSource, Summary = "No permitted services" };
        }

        var result = request.DataSource switch
        {
            WidgetDataSource.OverviewKpis => await BuildOverviewKpisAsync(request, scope, ct).ConfigureAwait(false),
            WidgetDataSource.LatencySeries => await BuildLatencySeriesAsync(request, scope, ct).ConfigureAwait(false),
            WidgetDataSource.ThroughputSeries => await BuildThroughputSeriesAsync(request, scope, ct).ConfigureAwait(false),
            WidgetDataSource.ErrorRateSeries => await BuildErrorRateSeriesAsync(request, scope, ct).ConfigureAwait(false),
            WidgetDataSource.StatusDistribution => await BuildStatusDistributionAsync(request, scope, ct).ConfigureAwait(false),
            WidgetDataSource.SlowestEndpoints => await BuildEndpointsTopNAsync(request, scope, sortByLatency: true, limit, ct).ConfigureAwait(false),
            WidgetDataSource.BusiestEndpoints => await BuildEndpointsTopNAsync(request, scope, sortByLatency: false, limit, ct).ConfigureAwait(false),
            WidgetDataSource.EndpointTable => await BuildEndpointTableAsync(request, scope, limit, ct).ConfigureAwait(false),
            WidgetDataSource.RuntimeCpuSeries or WidgetDataSource.RuntimeMemorySeries or WidgetDataSource.RuntimeGcSeries or WidgetDataSource.RuntimeThreadPoolSeries
                => await BuildRuntimeSeriesAsync(request.DataSource, scope, ct).ConfigureAwait(false),
            WidgetDataSource.CustomMetricSeries => await BuildCustomMetricSeriesAsync(request, scope, ct).ConfigureAwait(false),
            WidgetDataSource.RecentLogs => await BuildRecentLogsAsync(request, scope, limit, ct).ConfigureAwait(false),
            WidgetDataSource.RecentTraces => await BuildRecentTracesAsync(request, scope, limit, ct).ConfigureAwait(false),
            WidgetDataSource.LatencyHistogram => await BuildLatencyHistogramAsync(request, scope, ct).ConfigureAwait(false),
            WidgetDataSource.LatencyHeatmap => await BuildLatencyHeatmapAsync(request, scope, ct).ConfigureAwait(false),
            WidgetDataSource.DependencyBreakdown => await BuildDependencyBreakdownAsync(scope, limit, ct).ConfigureAwait(false),
            WidgetDataSource.ExceptionBreakdown => await BuildExceptionBreakdownAsync(scope, limit, ct).ConfigureAwait(false),
            WidgetDataSource.ActiveAlerts => await BuildActiveAlertsAsync(scope, limit, ct).ConfigureAwait(false),
            _ => new WidgetQueryResult { Summary = "No data" }
        };
        result.DataSource = request.DataSource;
        return result;
    }

    private static DateTime? ToUtc(DateTime? value)
        => value is { } v ? v.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : v.ToUniversalTime() : null;

    /// <summary>Entry spans by default. A category such as SQL or HttpClient selects the calls of that kind instead.</summary>
    private async ValueTask<(AnalyticsData Data, List<SpanRollup> Rows, RollupStats Stats)> LoadAsync(WidgetQueryRequest request, AnalyticsScope scope, CancellationToken ct)
    {
        var data = await Analytics.LoadAsync(scope, ct).ConfigureAwait(false);
        var category = request.Category?.Trim() ?? string.Empty;
        var endpoint = request.Endpoint?.Trim() ?? string.Empty;
        var rows = data.Rows
            .Where(r => category.Length > 0 ? r.Category.Equals(category, StringComparison.OrdinalIgnoreCase) : r.IsEntry)
            .Where(r => endpoint.Length == 0 || r.Name.Contains(endpoint, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return (data with { Rows = rows }, rows, RollupStats.From(rows));
    }

    private static string FormatLabel(DateTime timestampUtc, int stepSeconds)
        => timestampUtc.ToString(stepSeconds >= 86_400 ? "MM-dd" : stepSeconds >= 3600 ? "MM-dd HH:mm" : stepSeconds >= 60 ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture);

    private static List<WidgetSeriesPoint> MapSeries(TimeSeries series, Func<SeriesPoint, (double Value, double? Secondary)> select)
        => series.Points.Select(p =>
        {
            var (value, secondary) = select(p);
            return new WidgetSeriesPoint { TimestampUtc = p.TimestampUtc, Label = FormatLabel(p.TimestampUtc, series.StepSeconds), Value = value, SecondaryValue = secondary };
        }).ToList();

    private static WidgetSeriesPoint Labeled(string key, string label, double value, string category)
        => new() { Label = label, Value = value, Category = category, Metadata = new Dictionary<string, string> { ["key"] = key } };

    private async ValueTask<WidgetQueryResult> BuildOverviewKpisAsync(WidgetQueryRequest request, AnalyticsScope scope, CancellationToken ct)
    {
        var (data, _, stats) = await LoadAsync(request, scope, ct).ConfigureAwait(false);
        var rps = Math.Round(stats.Count / data.Seconds, 2);
        var average = RollupStats.Round(stats.AverageMs);
        var errorRate = RollupStats.Round(stats.ErrorRatePercent);
        var alerts = await Analytics.GetActiveAlertsAsync(_analysis, scope, ct).ConfigureAwait(false);

        return new WidgetQueryResult
        {
            PrimaryValue = average,
            SecondaryValue = errorRate,
            Unit = "ms",
            Summary = string.Create(CultureInfo.InvariantCulture, $"{stats.Count} requests · {rps} req/s · {errorRate}% errors"),
            Points =
            [
                Labeled("requests", "Requests", stats.Count, "count"),
                Labeled("rps", "RPS", rps, "req/s"),
                Labeled("avgLatency", "Avg Latency", average, "ms"),
                Labeled("p95Latency", "P95 Latency", RollupStats.Round(stats.Percentile(95)), "ms"),
                Labeled("errorRate", "Error Rate", errorRate, "%"),
                Labeled("activeAlerts", "Active Alerts", alerts.Count, "count")
            ]
        };
    }

    private async ValueTask<WidgetQueryResult> BuildLatencySeriesAsync(WidgetQueryRequest request, AnalyticsScope scope, CancellationToken ct)
    {
        var (data, rows, stats) = await LoadAsync(request, scope, ct).ConfigureAwait(false);
        return new WidgetQueryResult
        {
            PrimaryValue = RollupStats.Round(stats.AverageMs),
            SecondaryValue = RollupStats.Round(stats.Percentile(95)),
            Unit = "ms",
            Points = MapSeries(TelemetryAnalytics.CreateSeries(rows, data.FromUtc, data.ToUtc, SeriesPoints), p => (p.AvgMs, p.P95Ms))
        };
    }

    private async ValueTask<WidgetQueryResult> BuildThroughputSeriesAsync(WidgetQueryRequest request, AnalyticsScope scope, CancellationToken ct)
    {
        var (data, rows, stats) = await LoadAsync(request, scope, ct).ConfigureAwait(false);
        return new WidgetQueryResult
        {
            PrimaryValue = stats.Count,
            SecondaryValue = stats.Errors,
            Unit = "req",
            Points = MapSeries(TelemetryAnalytics.CreateSeries(rows, data.FromUtc, data.ToUtc, SeriesPoints), p => (p.Count, p.ErrorCount))
        };
    }

    private async ValueTask<WidgetQueryResult> BuildErrorRateSeriesAsync(WidgetQueryRequest request, AnalyticsScope scope, CancellationToken ct)
    {
        var (data, rows, stats) = await LoadAsync(request, scope, ct).ConfigureAwait(false);
        return new WidgetQueryResult
        {
            PrimaryValue = RollupStats.Round(stats.ErrorRatePercent),
            Unit = "%",
            Points = MapSeries(TelemetryAnalytics.CreateSeries(rows, data.FromUtc, data.ToUtc, SeriesPoints), p => (p.Count > 0 ? RollupStats.Round((double)p.ErrorCount / p.Count * 100.0) : 0, p.ErrorCount))
        };
    }

    private async ValueTask<WidgetQueryResult> BuildStatusDistributionAsync(WidgetQueryRequest request, AnalyticsScope scope, CancellationToken ct)
    {
        var (_, rows, _) = await LoadAsync(request, scope, ct).ConfigureAwait(false);
        List<WidgetSeriesPoint> points =
        [
            Labeled("status2xx", "2xx Success", RuntimeLensDashboardMiddleware.CountStatus(rows, 200), "green"),
            Labeled("status3xx", "3xx Redirect", RuntimeLensDashboardMiddleware.CountStatus(rows, 300), "blue"),
            Labeled("status4xx", "4xx Client error", RuntimeLensDashboardMiddleware.CountStatus(rows, 400), "amber"),
            Labeled("status5xx", "5xx Server error", RuntimeLensDashboardMiddleware.CountStatus(rows, 500), "red")
        ];
        return new WidgetQueryResult { PrimaryValue = points.Sum(p => p.Value), Unit = "req", Points = points.Where(p => p.Value > 0).ToList() };
    }

    private async ValueTask<WidgetQueryResult> BuildEndpointsTopNAsync(WidgetQueryRequest request, AnalyticsScope scope, bool sortByLatency, int limit, CancellationToken ct)
    {
        var (data, rows, _) = await LoadAsync(request, scope, ct).ConfigureAwait(false);
        var operations = Analytics.GetOperations(data with { Rows = AsEntries(rows) });
        var points = (sortByLatency ? operations.OrderByDescending(o => o.AvgLatencyMs) : operations.OrderByDescending(o => o.Count)).Take(limit).Select(o => new WidgetSeriesPoint
        {
            Label = o.OperationName,
            Value = sortByLatency ? o.AvgLatencyMs : o.Count,
            SecondaryValue = sortByLatency ? o.Count : o.AvgLatencyMs,
            Category = o.ErrorCount > 0 ? "red" : o.AvgLatencyMs >= SlowThresholdMs ? "amber" : "blue"
        }).ToList();
        return new WidgetQueryResult { PrimaryValue = points.FirstOrDefault()?.Value ?? 0, Unit = sortByLatency ? "ms" : "calls", Points = points };
    }

    private async ValueTask<WidgetQueryResult> BuildEndpointTableAsync(WidgetQueryRequest request, AnalyticsScope scope, int limit, CancellationToken ct)
    {
        var (data, rows, _) = await LoadAsync(request, scope, ct).ConfigureAwait(false);
        var operations = Analytics.GetOperations(data with { Rows = AsEntries(rows) });
        return new WidgetQueryResult
        {
            PrimaryValue = operations.Count,
            Columns = ["Endpoint", "Calls", "Avg (ms)", "P95 (ms)", "Error %"],
            Rows = operations.Take(limit).Select(o => new Dictionary<string, string>
            {
                ["Endpoint"] = o.OperationName,
                ["Calls"] = o.Count.ToString(CultureInfo.InvariantCulture),
                ["Avg (ms)"] = o.AvgLatencyMs.ToString("F2", CultureInfo.InvariantCulture),
                ["P95 (ms)"] = o.P95LatencyMs.ToString("F2", CultureInfo.InvariantCulture),
                ["Error %"] = o.ErrorRatePercent.ToString("F1", CultureInfo.InvariantCulture)
            }).ToList()
        };
    }

    /// <summary>Operations are computed from entries; a category filter already selected the rows that count.</summary>
    private static List<SpanRollup> AsEntries(List<SpanRollup> rows)
        => rows.TrueForAll(r => r.IsEntry) ? rows : rows.Select(r => r.IsEntry ? r : new SpanRollup
        {
            BucketUtc = r.BucketUtc, ResolutionSeconds = r.ResolutionSeconds, ServiceName = r.ServiceName, Environment = r.Environment, InstanceId = r.InstanceId,
            IsEntry = true, Kind = r.Kind, Category = r.Category, Name = r.Name, StatusCode = r.StatusCode, ErrorType = r.ErrorType, Count = r.Count,
            ErrorCount = r.ErrorCount, SumDurationMs = r.SumDurationMs, MaxDurationMs = r.MaxDurationMs, SumMemoryBytes = r.SumMemoryBytes, Histogram = r.Histogram
        }).ToList();

    private async ValueTask<WidgetQueryResult> BuildRuntimeSeriesAsync(WidgetDataSource source, AnalyticsScope scope, CancellationToken ct)
    {
        var snapshots = (await _store.GetRuntimeSnapshotsAsync(scope.SamplesFromUtc, scope.ToUtc, scope.Service, scope.Environment, scope.Instance, 600, ct).ConfigureAwait(false))
            .Where(s => scope.AllowedServices is null || scope.AllowedServices.Contains(s.ServiceName))
            .OrderBy(s => s.TimestampUtc)
            .ToList();

        var includesNow = scope.ToUtc is null || scope.ToUtc >= DateTime.UtcNow.AddMinutes(-2);
        if (snapshots.Count == 0 && includesNow && _runtimeCollector != null && (scope.AllowedServices is null || scope.AllowedServices.Contains(_options.ServiceName)))
        {
            snapshots.Add(_runtimeCollector.Collect());
        }

        // Several instances report at slightly different times: show the average of each interval instead of jumping between them.
        var size = Math.Max(1, (int)Math.Ceiling(snapshots.Count / 60.0));
        var points = snapshots.Chunk(Math.Max(size, snapshots.Select(s => s.InstanceId).Distinct(StringComparer.OrdinalIgnoreCase).Count())).Select(group =>
        {
            var (value, secondary) = source switch
            {
                WidgetDataSource.RuntimeCpuSeries => (group.Average(s => s.CpuUsagePercent), (double?)null),
                WidgetDataSource.RuntimeMemorySeries => (group.Average(s => s.WorkingSetBytes / 1048576.0), group.Average(s => s.ManagedHeapBytes / 1048576.0)),
                WidgetDataSource.RuntimeGcSeries => (group.Average(s => s.GcPauseTimePercentage), group.Average(s => (double)s.Gen2Collections)),
                _ => (group.Average(s => (double)s.ThreadPoolWorkerThreads), group.Average(s => (double)s.ThreadPoolQueueLength))
            };
            return new WidgetSeriesPoint
            {
                TimestampUtc = group[^1].TimestampUtc,
                Label = group[^1].TimestampUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Value = Math.Round(value, 2),
                SecondaryValue = secondary is { } s ? Math.Round(s, 2) : null
            };
        }).ToList();

        return new WidgetQueryResult
        {
            PrimaryValue = points.LastOrDefault()?.Value ?? 0,
            SecondaryValue = points.LastOrDefault()?.SecondaryValue,
            Unit = source switch { WidgetDataSource.RuntimeCpuSeries or WidgetDataSource.RuntimeGcSeries => "%", WidgetDataSource.RuntimeMemorySeries => "MB", _ => "threads" },
            Points = points
        };
    }

    private async ValueTask<WidgetQueryResult> BuildCustomMetricSeriesAsync(WidgetQueryRequest request, AnalyticsScope scope, CancellationToken ct)
    {
        var metricName = request.MetricName?.Trim() ?? string.Empty;
        if (metricName.Length == 0)
        {
            metricName = (await _store.GetMetricNamesAsync(scope.AllowedServices, ct).ConfigureAwait(false)).FirstOrDefault() ?? string.Empty;
        }
        if (metricName.Length == 0) return new WidgetQueryResult();

        var points = scope.IsEmpty ? [] : await MetricSeriesBuilder.ReadAsync(_store, metricName, scope, ct).ConfigureAwait(false);

        // A widget shows one line, so the most complete series represents the metric.
        var series = MetricSeriesBuilder.Build(points).MaxBy(s => s.Points.Count);
        return new WidgetQueryResult
        {
            PrimaryValue = series?.Latest ?? 0,
            Unit = points.LastOrDefault()?.Unit ?? string.Empty,
            Summary = metricName,
            Points = series?.Points.Select(p => new WidgetSeriesPoint
            {
                TimestampUtc = p.TimestampUtc,
                Label = p.TimestampUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Value = p.Value,
                Category = metricName
            }).ToList() ?? []
        };
    }

    private async ValueTask<WidgetQueryResult> BuildRecentLogsAsync(WidgetQueryRequest request, AnalyticsScope scope, int limit, CancellationToken ct)
    {
        var page = await _store.QueryLogsAsync(new LogQueryOptions
        {
            FromUtc = scope.FromUtc,
            ToUtc = scope.ToUtc,
            ServiceName = scope.Service,
            Environment = scope.Environment,
            InstanceId = scope.Instance,
            AllowedServices = scope.AllowedServices,
            Endpoint = request.Endpoint ?? string.Empty,
            PageSize = Math.Min(50, limit)
        }, ct).ConfigureAwait(false);

        return new WidgetQueryResult
        {
            PrimaryValue = page.TotalCount,
            Columns = ["Timestamp", "Severity", "Category", "Message", "TraceId"],
            Rows = page.Items.Select(l => new Dictionary<string, string>
            {
                ["Timestamp"] = l.TimestampUtc.ToString("O", CultureInfo.InvariantCulture),
                ["Severity"] = l.Severity.ToString(),
                ["Category"] = l.Category,
                ["Message"] = l.Message,
                ["TraceId"] = l.TraceId
            }).ToList()
        };
    }

    private async ValueTask<WidgetQueryResult> BuildRecentTracesAsync(WidgetQueryRequest request, AnalyticsScope scope, int limit, CancellationToken ct)
    {
        var page = await _store.QueryTracesAsync(new TraceQueryOptions
        {
            FromUtc = scope.FromUtc,
            ToUtc = scope.ToUtc,
            ServiceName = scope.Service,
            Environment = scope.Environment,
            InstanceId = scope.Instance,
            AllowedServices = scope.AllowedServices,
            Category = request.Category ?? string.Empty,
            Endpoint = request.Endpoint ?? string.Empty,
            SlowThresholdMs = SlowThresholdMs,
            PageSize = Math.Min(40, limit)
        }, ct).ConfigureAwait(false);

        return new WidgetQueryResult
        {
            PrimaryValue = page.TotalCount,
            Unit = "ms",
            Points = page.Items.Reverse().Select(t => new WidgetSeriesPoint
            {
                TimestampUtc = t.StartTimestampUtc,
                Label = string.IsNullOrEmpty(t.Endpoint) ? t.OperationName : t.Endpoint,
                Value = RollupStats.Round(t.DurationMs),
                Category = t.IsError() ? "Error" : t.DurationMs >= SlowThresholdMs ? "Slow" : "OK",
                Metadata = new Dictionary<string, string> { ["traceId"] = t.TraceId, ["spanId"] = t.SpanId }
            }).ToList()
        };
    }

    private async ValueTask<WidgetQueryResult> BuildLatencyHistogramAsync(WidgetQueryRequest request, AnalyticsScope scope, CancellationToken ct)
    {
        var (_, _, stats) = await LoadAsync(request, scope, ct).ConfigureAwait(false);
        return new WidgetQueryResult
        {
            PrimaryValue = stats.Count,
            Unit = "traces",
            Points = LatencyBuckets.Select(b => new WidgetSeriesPoint
            {
                Label = b.Label,
                Value = stats.CountBetween(b.From, b.To),
                Category = b.From >= SlowThresholdMs ? "amber" : "blue"
            }).ToList()
        };
    }

    private async ValueTask<WidgetQueryResult> BuildLatencyHeatmapAsync(WidgetQueryRequest request, AnalyticsScope scope, CancellationToken ct)
    {
        const double fastMs = 50;
        var (data, rows, stats) = await LoadAsync(request, scope, ct).ConfigureAwait(false);
        var resolution = rows.Count > 0 ? rows.Max(r => r.ResolutionSeconds) : 10;
        var step = TelemetryAnalytics.SelectStep(data.ToUtc - data.FromUtc, resolution, HeatmapColumns);
        var ticks = step * TimeSpan.TicksPerSecond;
        var columns = rows.GroupBy(r => r.BucketUtc.Ticks / ticks).ToDictionary(g => g.Key, RollupStats.From);

        var points = new List<WidgetSeriesPoint>();
        for (var slot = data.FromUtc.Ticks / ticks; stats.Count > 0 && slot <= data.ToUtc.Ticks / ticks; slot++)
        {
            columns.TryGetValue(slot, out var column);
            var start = new DateTime(slot * ticks, DateTimeKind.Utc);
            points.Add(new WidgetSeriesPoint
            {
                TimestampUtc = start,
                Label = FormatLabel(start, step),
                Value = column?.CountBetween(0, fastMs) ?? 0,
                SecondaryValue = column?.CountBetween(fastMs, SlowThresholdMs) ?? 0,
                Metadata = new Dictionary<string, string> { ["slow"] = (column?.CountAbove(SlowThresholdMs) ?? 0).ToString(CultureInfo.InvariantCulture) }
            });
        }
        return new WidgetQueryResult { PrimaryValue = stats.Count, Points = points };
    }

    private async ValueTask<WidgetQueryResult> BuildDependencyBreakdownAsync(AnalyticsScope scope, int limit, CancellationToken ct)
    {
        var data = await Analytics.LoadAsync(scope, ct).ConfigureAwait(false);
        var points = data.Rows
            .Where(r => r.DependencySystem.Length > 0)
            .GroupBy(r => (r.DependencyType, r.DependencySystem))
            .Select(g => new WidgetSeriesPoint
            {
                Label = g.Key.DependencySystem,
                Value = g.Sum(r => r.Count),
                SecondaryValue = RollupStats.Round(RollupStats.From(g).AverageMs),
                Category = g.Key.DependencyType switch
                {
                    DependencyTypes.Database => "purple",
                    DependencyTypes.Cache => "red",
                    DependencyTypes.Http => "cyan",
                    DependencyTypes.Messaging => "amber",
                    DependencyTypes.Search => "green",
                    _ => "blue"
                },
                Metadata = new Dictionary<string, string> { ["key"] = "system:" + g.Key.DependencySystem }
            })
            .OrderByDescending(p => p.Value)
            .Take(limit)
            .ToList();
        return new WidgetQueryResult { PrimaryValue = points.Sum(p => p.Value), Unit = "calls", Points = points };
    }

    private async ValueTask<WidgetQueryResult> BuildExceptionBreakdownAsync(AnalyticsScope scope, int limit, CancellationToken ct)
    {
        var groups = TelemetryAnalytics.GetExceptions(await Analytics.LoadAsync(scope, ct).ConfigureAwait(false));
        return new WidgetQueryResult
        {
            PrimaryValue = groups.Sum(g => g.Count),
            Unit = "exceptions",
            Points = groups.Take(limit).Select(g => new WidgetSeriesPoint { Label = g.Type, Value = g.Count, Category = "red" }).ToList()
        };
    }

    private async ValueTask<WidgetQueryResult> BuildActiveAlertsAsync(AnalyticsScope scope, int limit, CancellationToken ct)
    {
        var alerts = await Analytics.GetActiveAlertsAsync(_analysis, scope, ct).ConfigureAwait(false);
        return new WidgetQueryResult
        {
            PrimaryValue = alerts.Count,
            Columns = ["Rule", "Severity", "State", "Message", "Timestamp"],
            Rows = alerts.Take(limit).Select(a => new Dictionary<string, string>
            {
                ["Rule"] = a.RuleName,
                ["RuleId"] = a.RuleId ?? string.Empty,
                ["Severity"] = a.Severity.ToString(),
                ["State"] = a.State.ToString(),
                ["Message"] = a.Message,
                ["Timestamp"] = a.TimestampUtc.ToString("O", CultureInfo.InvariantCulture)
            }).ToList()
        };
    }
}
