using System.Globalization;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Metrics;
using RuntimeLens.Options;

namespace RuntimeLens.Dashboard.Services;

/// <summary>
/// Safe, strongly-typed server-side widget query execution engine powering all 15 Dashboard Builder
/// widget types from real telemetry data with zero arbitrary query or SQL injection surface.
/// </summary>
public sealed class WidgetQueryEngine
{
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
    }

    public async ValueTask<WidgetQueryResult> ExecuteAsync(
        WidgetQueryRequest request,
        CancellationToken ct = default,
        HashSet<string>? allowedServices = null)
    {
        request ??= new WidgetQueryRequest();
        var limit = Math.Max(1, Math.Min(200, request.Limit));

        if (allowedServices != null)
        {
            if (allowedServices.Count == 0)
            {
                return new WidgetQueryResult { DataSource = request.DataSource, Summary = "No permitted services" };
            }

            if (!string.IsNullOrWhiteSpace(request.ServiceName) && !allowedServices.Contains(request.ServiceName.Trim()))
            {
                return new WidgetQueryResult { DataSource = request.DataSource, Summary = "Service not permitted" };
            }

            if (string.IsNullOrWhiteSpace(request.ServiceName) && allowedServices.Count == 1)
            {
                request = new WidgetQueryRequest
                {
                    DataSource = request.DataSource,
                    FromUtc = request.FromUtc,
                    ToUtc = request.ToUtc,
                    ServiceName = allowedServices.First(),
                    Environment = request.Environment,
                    InstanceId = request.InstanceId,
                    Category = request.Category,
                    Endpoint = request.Endpoint,
                    MetricName = request.MetricName,
                    Limit = request.Limit
                };
            }
        }

        switch (request.DataSource)
        {
            case WidgetDataSource.OverviewKpis:
                return await BuildOverviewKpisAsync(request, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.LatencySeries:
                return await BuildLatencySeriesAsync(request, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.ThroughputSeries:
                return await BuildThroughputSeriesAsync(request, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.ErrorRateSeries:
                return await BuildErrorRateSeriesAsync(request, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.StatusDistribution:
                return await BuildStatusDistributionAsync(request, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.SlowestEndpoints:
                return await BuildEndpointsTopNAsync(request, sortByLatency: true, limit, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.BusiestEndpoints:
                return await BuildEndpointsTopNAsync(request, sortByLatency: false, limit, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.EndpointTable:
                return await BuildEndpointTableAsync(request, limit, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.RuntimeCpuSeries:
                return await BuildRuntimeSeriesAsync(request, "cpu", allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.RuntimeMemorySeries:
                return await BuildRuntimeSeriesAsync(request, "memory", allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.RuntimeGcSeries:
                return await BuildRuntimeSeriesAsync(request, "gc", allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.RuntimeThreadPoolSeries:
                return await BuildRuntimeSeriesAsync(request, "threadpool", allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.CustomMetricSeries:
                return await BuildCustomMetricSeriesAsync(request, limit, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.RecentLogs:
                return await BuildRecentLogsAsync(request, limit, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.RecentTraces:
                return await BuildRecentTracesAsync(request, limit, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.LatencyHistogram:
                return await BuildLatencyHistogramAsync(request, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.LatencyHeatmap:
                return await BuildLatencyHeatmapAsync(request, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.DependencyBreakdown:
                return await BuildDependencyBreakdownAsync(request, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.ExceptionBreakdown:
                return await BuildExceptionBreakdownAsync(request, limit, allowedServices, ct).ConfigureAwait(false);
            case WidgetDataSource.ActiveAlerts:
                return BuildActiveAlerts(limit, allowedServices);
            default:
                return new WidgetQueryResult { DataSource = request.DataSource, Summary = "No data" };
        }
    }

    private async ValueTask<List<TraceSnapshot>> GetFilteredRootTracesAsync(WidgetQueryRequest req, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var all = await _store.GetTracesInRangeAsync(req.FromUtc, req.ToUtc, req.ServiceName, req.Environment, req.InstanceId, 3000, ct).ConfigureAwait(false);
        if (allowedServices != null)
        {
            all = all.Where(t => !string.IsNullOrWhiteSpace(t.ServiceName) && allowedServices.Contains(t.ServiceName)).ToList();
        }
        var roots = all.Where(t => string.IsNullOrEmpty(t.ParentSpanId)).ToList();
        if (roots.Count == 0 && all.Count > 0) roots = all.ToList();

        if (!string.IsNullOrWhiteSpace(req.Category))
        {
            roots = roots.Where(t => t.Category.Equals(req.Category.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        }
        if (!string.IsNullOrWhiteSpace(req.Endpoint))
        {
            roots = roots.Where(t => t.Endpoint.Contains(req.Endpoint.Trim(), StringComparison.OrdinalIgnoreCase) || t.OperationName.Contains(req.Endpoint.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        }

        return roots;
    }

    private async ValueTask<WidgetQueryResult> BuildOverviewKpisAsync(WidgetQueryRequest req, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var roots = await GetFilteredRootTracesAsync(req, allowedServices, ct).ConfigureAwait(false);
        var total = roots.Count;
        var durations = roots.Select(t => t.DurationMs).OrderBy(d => d).ToArray();
        var avg = total > 0 ? Math.Round(durations.Average(), 2) : 0;
        var p95 = ComputePercentile(durations, 95);
        var errors = roots.Count(IsError);
        var errRate = total > 0 ? Math.Round((double)errors / total * 100.0, 2) : 0;

        var spanSec = total > 1
            ? Math.Max(1.0, (roots.Max(t => t.StartTimestampUtc) - roots.Min(t => t.StartTimestampUtc)).TotalSeconds)
            : 1.0;
        var rps = Math.Round(total / spanSec, 2);
        var activeAlertsCount = allowedServices is null
            ? _analysis.GetActiveAlerts().Count
            : _analysis.GetActiveAlerts().Count(a => !string.IsNullOrWhiteSpace(a.ServiceName) && allowedServices.Contains(a.ServiceName));

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.OverviewKpis,
            PrimaryValue = avg,
            SecondaryValue = errRate,
            Unit = "ms",
            Summary = $"{total} requests · {rps} req/s · {errRate}% errors",
            Points = new List<WidgetSeriesPoint>
            {
                new() { Label = "Requests", Value = total, Category = "count" },
                new() { Label = "RPS", Value = rps, Category = "req/s" },
                new() { Label = "Avg Latency", Value = avg, Category = "ms" },
                new() { Label = "P95 Latency", Value = p95, Category = "ms" },
                new() { Label = "Error Rate", Value = errRate, Category = "%" },
                new() { Label = "Active Alerts", Value = activeAlertsCount, Category = "count" }
            }
        };
    }

    private async ValueTask<WidgetQueryResult> BuildLatencySeriesAsync(WidgetQueryRequest req, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var roots = await GetFilteredRootTracesAsync(req, allowedServices, ct).ConfigureAwait(false);
        var ordered = roots.OrderBy(t => t.StartTimestampUtc).TakeLast(40).ToList();
        var points = ordered.Select(t => new WidgetSeriesPoint
        {
            TimestampUtc = t.StartTimestampUtc,
            Label = t.StartTimestampUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            Value = Math.Round(t.DurationMs, 2),
            Category = IsError(t) ? "Error" : (t.DurationMs >= _options.Filters.SlowRequestThresholdMs ? "Slow" : "OK"),
            Metadata = new Dictionary<string, string> { ["traceId"] = t.TraceId, ["operation"] = t.OperationName }
        }).ToList();

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.LatencySeries,
            PrimaryValue = ordered.Count > 0 ? Math.Round(ordered.Average(x => x.DurationMs), 2) : 0,
            Unit = "ms",
            Points = points
        };
    }

    private async ValueTask<WidgetQueryResult> BuildThroughputSeriesAsync(WidgetQueryRequest req, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var roots = await GetFilteredRootTracesAsync(req, allowedServices, ct).ConfigureAwait(false);
        var grouped = roots
            .GroupBy(t => new DateTime(t.StartTimestampUtc.Year, t.StartTimestampUtc.Month, t.StartTimestampUtc.Day, t.StartTimestampUtc.Hour, t.StartTimestampUtc.Minute, 0, DateTimeKind.Utc))
            .OrderBy(g => g.Key)
            .TakeLast(30)
            .Select(g => new WidgetSeriesPoint
            {
                TimestampUtc = g.Key,
                Label = g.Key.ToString("HH:mm", CultureInfo.InvariantCulture),
                Value = g.Count(),
                SecondaryValue = g.Count(IsError)
            }).ToList();

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.ThroughputSeries,
            PrimaryValue = roots.Count,
            Unit = "req",
            Points = grouped
        };
    }

    private async ValueTask<WidgetQueryResult> BuildErrorRateSeriesAsync(WidgetQueryRequest req, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var roots = await GetFilteredRootTracesAsync(req, allowedServices, ct).ConfigureAwait(false);
        var grouped = roots
            .GroupBy(t => new DateTime(t.StartTimestampUtc.Year, t.StartTimestampUtc.Month, t.StartTimestampUtc.Day, t.StartTimestampUtc.Hour, t.StartTimestampUtc.Minute, 0, DateTimeKind.Utc))
            .OrderBy(g => g.Key)
            .TakeLast(30)
            .Select(g =>
            {
                var errPct = g.Any() ? Math.Round((double)g.Count(IsError) / g.Count() * 100.0, 2) : 0;
                return new WidgetSeriesPoint
                {
                    TimestampUtc = g.Key,
                    Label = g.Key.ToString("HH:mm", CultureInfo.InvariantCulture),
                    Value = errPct,
                    SecondaryValue = g.Count(IsError)
                };
            }).ToList();

        var totalErr = roots.Count > 0 ? Math.Round((double)roots.Count(IsError) / roots.Count * 100.0, 2) : 0;
        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.ErrorRateSeries,
            PrimaryValue = totalErr,
            Unit = "%",
            Points = grouped
        };
    }

    private async ValueTask<WidgetQueryResult> BuildStatusDistributionAsync(WidgetQueryRequest req, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var roots = await GetFilteredRootTracesAsync(req, allowedServices, ct).ConfigureAwait(false);
        int c2xx = 0, c3xx = 0, c4xx = 0, c5xx = 0, other = 0;

        foreach (var t in roots)
        {
            var code = t.HttpStatusCode ?? t.HttpDetails?.StatusCode ?? (t.Exception != null ? 500 : 200);
            if (code >= 200 && code < 300) c2xx++;
            else if (code >= 300 && code < 400) c3xx++;
            else if (code >= 400 && code < 500) c4xx++;
            else if (code >= 500) c5xx++;
            else other++;
        }

        var points = new List<WidgetSeriesPoint>
        {
            new() { Label = "2xx Success", Value = c2xx, Category = "green" },
            new() { Label = "3xx Redirect", Value = c3xx, Category = "blue" },
            new() { Label = "4xx Client Err", Value = c4xx, Category = "amber" },
            new() { Label = "5xx Server Err", Value = c5xx, Category = "red" }
        };
        if (other > 0) points.Add(new WidgetSeriesPoint { Label = "Other", Value = other, Category = "muted" });

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.StatusDistribution,
            PrimaryValue = roots.Count,
            Unit = "req",
            Points = points.Where(p => p.Value > 0).ToList()
        };
    }

    private async ValueTask<WidgetQueryResult> BuildEndpointsTopNAsync(WidgetQueryRequest req, bool sortByLatency, int limit, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var roots = await GetFilteredRootTracesAsync(req, allowedServices, ct).ConfigureAwait(false);
        var groups = roots
            .GroupBy(t => string.IsNullOrEmpty(t.Endpoint) ? t.OperationName : t.Endpoint, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                Endpoint = g.First().Endpoint is { Length: > 0 } ep ? ep : g.First().OperationName,
                Count = g.Count(),
                AvgMs = Math.Round(g.Average(x => x.DurationMs), 2),
                Errors = g.Count(IsError)
            });

        var sorted = sortByLatency
            ? groups.OrderByDescending(g => g.AvgMs).Take(limit)
            : groups.OrderByDescending(g => g.Count).Take(limit);

        var points = sorted.Select(g => new WidgetSeriesPoint
        {
            Label = g.Endpoint,
            Value = sortByLatency ? g.AvgMs : g.Count,
            SecondaryValue = sortByLatency ? g.Count : g.AvgMs,
            Category = g.Errors > 0 ? "red" : (g.AvgMs >= _options.Filters.SlowRequestThresholdMs ? "amber" : "blue")
        }).ToList();

        return new WidgetQueryResult
        {
            DataSource = sortByLatency ? WidgetDataSource.SlowestEndpoints : WidgetDataSource.BusiestEndpoints,
            PrimaryValue = points.Count > 0 ? points[0].Value : 0,
            Unit = sortByLatency ? "ms" : "calls",
            Points = points
        };
    }

    private async ValueTask<WidgetQueryResult> BuildEndpointTableAsync(WidgetQueryRequest req, int limit, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var roots = await GetFilteredRootTracesAsync(req, allowedServices, ct).ConfigureAwait(false);
        var rows = roots
            .GroupBy(t => string.IsNullOrEmpty(t.Endpoint) ? t.OperationName : t.Endpoint, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var durs = g.Select(x => x.DurationMs).OrderBy(d => d).ToArray();
                var errs = g.Count(IsError);
                return new
                {
                    Endpoint = g.First().Endpoint is { Length: > 0 } ep ? ep : g.First().OperationName,
                    Calls = g.Count(),
                    Avg = Math.Round(durs.Average(), 2),
                    P95 = ComputePercentile(durs, 95),
                    ErrPct = Math.Round((double)errs / g.Count() * 100.0, 1)
                };
            })
            .OrderByDescending(x => x.Avg)
            .Take(limit)
            .Select(x => new Dictionary<string, string>
            {
                ["Endpoint"] = x.Endpoint,
                ["Calls"] = x.Calls.ToString(CultureInfo.InvariantCulture),
                ["Avg (ms)"] = x.Avg.ToString("F2", CultureInfo.InvariantCulture),
                ["P95 (ms)"] = x.P95.ToString("F2", CultureInfo.InvariantCulture),
                ["Error %"] = x.ErrPct.ToString("F1", CultureInfo.InvariantCulture) + "%"
            }).ToList();

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.EndpointTable,
            PrimaryValue = rows.Count,
            Columns = new List<string> { "Endpoint", "Calls", "Avg (ms)", "P95 (ms)", "Error %" },
            Rows = rows
        };
    }

    private async ValueTask<WidgetQueryResult> BuildRuntimeSeriesAsync(WidgetQueryRequest req, string metricKind, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var snaps = (await _store.GetRuntimeSnapshotsAsync(req.FromUtc, req.ToUtc, req.ServiceName, req.Environment, req.InstanceId, 60, ct).ConfigureAwait(false)).ToList();
        if (allowedServices != null)
        {
            snaps = snaps.Where(s => !string.IsNullOrWhiteSpace(s.ServiceName) && allowedServices.Contains(s.ServiceName)).ToList();
        }
        var includesNow = !req.ToUtc.HasValue || req.ToUtc.Value >= DateTime.UtcNow.AddMinutes(-2);
        var hostServiceAllowed = allowedServices is null || allowedServices.Contains(_options.ServiceName ?? string.Empty);
        if (snaps.Count == 0 && includesNow && _runtimeCollector != null && hostServiceAllowed)
        {
            snaps.Add(_runtimeCollector.Collect());
        }

        var points = snaps.Select(s =>
        {
            double val = metricKind switch
            {
                "cpu" => s.CpuUsagePercent,
                "memory" => Math.Round(s.WorkingSetBytes / (1024.0 * 1024.0), 2),
                "gc" => s.Gen0Collections + s.Gen1Collections + s.Gen2Collections,
                _ => s.ThreadPoolWorkerThreads
            };
            double? sec = metricKind switch
            {
                "memory" => Math.Round(s.ManagedHeapBytes / (1024.0 * 1024.0), 2),
                "gc" => s.Gen2Collections,
                "threadpool" => s.ThreadPoolQueueLength,
                _ => null
            };
            return new WidgetSeriesPoint
            {
                TimestampUtc = s.TimestampUtc,
                Label = s.TimestampUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Value = val,
                SecondaryValue = sec
            };
        }).ToList();

        var latest = points.Count > 0 ? points[^1].Value : 0;
        var unit = metricKind switch { "cpu" => "%", "memory" => "MB", "gc" => "GC", _ => "threads" };

        return new WidgetQueryResult
        {
            DataSource = req.DataSource,
            PrimaryValue = latest,
            Unit = unit,
            Points = points
        };
    }

    private async ValueTask<WidgetQueryResult> BuildCustomMetricSeriesAsync(WidgetQueryRequest req, int limit, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var metricName = req.MetricName;
        if (string.IsNullOrWhiteSpace(metricName))
        {
            var names = await _store.GetMetricNamesAsync(ct).ConfigureAwait(false);
            metricName = names.FirstOrDefault() ?? string.Empty;
        }

        var pts = await _store.QueryMetricsAsync(new MetricQueryOptions
        {
            Name = metricName,
            FromUtc = req.FromUtc,
            ToUtc = req.ToUtc,
            ServiceName = req.ServiceName,
            Environment = req.Environment,
            InstanceId = req.InstanceId,
            Limit = Math.Max(30, limit)
        }, ct).ConfigureAwait(false);

        if (allowedServices != null)
        {
            pts = pts.Where(p => !string.IsNullOrWhiteSpace(p.ServiceName) && allowedServices.Contains(p.ServiceName)).ToList();
        }

        var series = pts.Select(p => new WidgetSeriesPoint
        {
            TimestampUtc = p.TimestampUtc,
            Label = p.TimestampUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            Value = Math.Round(p.Value, 2),
            Category = p.Name
        }).ToList();

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.CustomMetricSeries,
            PrimaryValue = series.Count > 0 ? series[^1].Value : 0,
            Unit = pts.FirstOrDefault()?.Unit ?? string.Empty,
            Summary = metricName,
            Points = series
        };
    }

    private async ValueTask<WidgetQueryResult> BuildRecentLogsAsync(WidgetQueryRequest req, int limit, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var paged = await _store.QueryLogsAsync(new LogQueryOptions
        {
            FromUtc = req.FromUtc,
            ToUtc = req.ToUtc,
            ServiceName = req.ServiceName,
            Environment = req.Environment,
            InstanceId = req.InstanceId,
            Endpoint = req.Endpoint,
            Page = 1,
            PageSize = allowedServices != null && string.IsNullOrWhiteSpace(req.ServiceName) ? 200 : Math.Min(50, limit)
        }, ct).ConfigureAwait(false);

        var items = allowedServices != null
            ? paged.Items.Where(l => !string.IsNullOrWhiteSpace(l.ServiceName) && allowedServices.Contains(l.ServiceName)).Take(Math.Min(50, limit)).ToList()
            : paged.Items.ToList();

        var rows = items.Select(l => new Dictionary<string, string>
        {
            ["Timestamp"] = l.TimestampUtc.ToString("O", CultureInfo.InvariantCulture),
            ["Severity"] = l.Severity.ToString(),
            ["Category"] = l.Category,
            ["Message"] = l.Message,
            ["TraceId"] = l.TraceId
        }).ToList();

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.RecentLogs,
            PrimaryValue = allowedServices != null && string.IsNullOrWhiteSpace(req.ServiceName) ? items.Count : paged.TotalCount,
            Columns = new List<string> { "Timestamp", "Severity", "Category", "Message", "TraceId" },
            Rows = rows
        };
    }

    private async ValueTask<WidgetQueryResult> BuildRecentTracesAsync(WidgetQueryRequest req, int limit, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var roots = await GetFilteredRootTracesAsync(req, allowedServices, ct).ConfigureAwait(false);
        var recent = roots.OrderByDescending(t => t.StartTimestampUtc).Take(Math.Min(40, limit)).Reverse().ToList();
        var points = recent.Select(t => new WidgetSeriesPoint
        {
            TimestampUtc = t.StartTimestampUtc,
            Label = string.IsNullOrEmpty(t.Endpoint) ? t.OperationName : t.Endpoint,
            Value = Math.Round(t.DurationMs, 2),
            Category = IsError(t) ? "Error" : (t.DurationMs >= _options.Filters.SlowRequestThresholdMs ? "Slow" : "OK"),
            Metadata = new Dictionary<string, string> { ["traceId"] = t.TraceId, ["spanId"] = t.SpanId }
        }).ToList();

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.RecentTraces,
            PrimaryValue = roots.Count,
            Unit = "ms",
            Points = points
        };
    }

    private async ValueTask<WidgetQueryResult> BuildLatencyHistogramAsync(WidgetQueryRequest req, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var roots = await GetFilteredRootTracesAsync(req, allowedServices, ct).ConfigureAwait(false);
        var buckets = new (string Label, double Min, double Max)[]
        {
            ("<10ms", 0, 10),
            ("10–50ms", 10, 50),
            ("50–100ms", 50, 100),
            ("100–250ms", 100, 250),
            ("250–500ms", 250, 500),
            ("500ms–1s", 500, 1000),
            (">1s", 1000, double.MaxValue)
        };

        var points = buckets.Select(b => new WidgetSeriesPoint
        {
            Label = b.Label,
            Value = roots.Count(t => t.DurationMs >= b.Min && t.DurationMs < b.Max),
            Category = b.Min >= _options.Filters.SlowRequestThresholdMs ? "amber" : "blue"
        }).ToList();

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.LatencyHistogram,
            PrimaryValue = roots.Count,
            Unit = "traces",
            Points = points
        };
    }

    private async ValueTask<WidgetQueryResult> BuildLatencyHeatmapAsync(WidgetQueryRequest req, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var roots = await GetFilteredRootTracesAsync(req, allowedServices, ct).ConfigureAwait(false);
        var ordered = roots.OrderBy(t => t.StartTimestampUtc).TakeLast(120).ToList();
        var points = new List<WidgetSeriesPoint>();

        if (ordered.Count > 0)
        {
            var chunkSize = Math.Max(1, ordered.Count / 10);
            for (var i = 0; i < ordered.Count; i += chunkSize)
            {
                var slice = ordered.Skip(i).Take(chunkSize).ToList();
                var label = slice[0].StartTimestampUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                points.Add(new WidgetSeriesPoint
                {
                    Label = label,
                    Value = slice.Count(t => t.DurationMs < 50),
                    SecondaryValue = slice.Count(t => t.DurationMs >= 50 && t.DurationMs < _options.Filters.SlowRequestThresholdMs),
                    Metadata = new Dictionary<string, string>
                    {
                        ["slow"] = slice.Count(t => t.DurationMs >= _options.Filters.SlowRequestThresholdMs).ToString(CultureInfo.InvariantCulture)
                    }
                });
            }
        }

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.LatencyHeatmap,
            PrimaryValue = ordered.Count,
            Points = points
        };
    }

    private async ValueTask<WidgetQueryResult> BuildDependencyBreakdownAsync(WidgetQueryRequest req, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var all = await _store.GetTracesInRangeAsync(req.FromUtc, req.ToUtc, req.ServiceName, req.Environment, req.InstanceId, 3000, ct).ConfigureAwait(false);
        if (allowedServices != null)
        {
            all = all.Where(t => !string.IsNullOrWhiteSpace(t.ServiceName) && allowedServices.Contains(t.ServiceName)).ToList();
        }
        var sqlCount = all.Count(t => t.SqlDetails != null || t.Category.Equals("SQL", StringComparison.OrdinalIgnoreCase) || t.Category.Equals("Database", StringComparison.OrdinalIgnoreCase));
        var redisCount = all.Count(t => t.RedisDetails != null || t.Category.Equals("REDIS", StringComparison.OrdinalIgnoreCase));
        var outHttpCount = all.Count(t => t.HttpDetails != null && t.HttpDetails.IsOutgoing);
        var appCount = Math.Max(0, all.Count - sqlCount - redisCount - outHttpCount);

        var points = new List<WidgetSeriesPoint>
        {
            new() { Label = "SQL / Database", Value = sqlCount, Category = "purple" },
            new() { Label = "Redis Cache", Value = redisCount, Category = "red" },
            new() { Label = "Outgoing HTTP", Value = outHttpCount, Category = "cyan" },
            new() { Label = "Application / HTTP", Value = appCount, Category = "blue" }
        }.Where(p => p.Value > 0).ToList();

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.DependencyBreakdown,
            PrimaryValue = sqlCount + redisCount + outHttpCount,
            Unit = "calls",
            Points = points
        };
    }

    private async ValueTask<WidgetQueryResult> BuildExceptionBreakdownAsync(WidgetQueryRequest req, int limit, HashSet<string>? allowedServices, CancellationToken ct)
    {
        var all = await _store.GetTracesInRangeAsync(req.FromUtc, req.ToUtc, req.ServiceName, req.Environment, req.InstanceId, 3000, ct).ConfigureAwait(false);
        if (allowedServices != null)
        {
            all = all.Where(t => !string.IsNullOrWhiteSpace(t.ServiceName) && allowedServices.Contains(t.ServiceName)).ToList();
        }
        var groups = all
            .Where(t => t.Exception != null)
            .GroupBy(t => t.Exception!.Type, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Take(limit)
            .Select(g => new WidgetSeriesPoint
            {
                Label = g.Key,
                Value = g.Count(),
                Category = "red"
            }).ToList();

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.ExceptionBreakdown,
            PrimaryValue = groups.Sum(g => g.Value),
            Unit = "exceptions",
            Points = groups
        };
    }

    private WidgetQueryResult BuildActiveAlerts(int limit, HashSet<string>? allowedServices)
    {
        var allAlerts = _analysis.GetActiveAlerts();
        var filtered = allowedServices is null
            ? allAlerts
            : allAlerts.Where(a => !string.IsNullOrWhiteSpace(a.ServiceName) && allowedServices.Contains(a.ServiceName));
        var alerts = filtered.Take(limit).ToList();
        var rows = alerts.Select(a => new Dictionary<string, string>
        {
            ["Rule"] = a.RuleName,
            ["Severity"] = a.Severity.ToString(),
            ["State"] = a.State.ToString(),
            ["Message"] = a.Message,
            ["Timestamp"] = a.TimestampUtc.ToString("O", CultureInfo.InvariantCulture)
        }).ToList();

        return new WidgetQueryResult
        {
            DataSource = WidgetDataSource.ActiveAlerts,
            PrimaryValue = alerts.Count,
            Columns = new List<string> { "Rule", "Severity", "State", "Message", "Timestamp" },
            Rows = rows
        };
    }

    private static bool IsError(TraceSnapshot t)
        => t.Exception != null || (t.HttpStatusCode.HasValue && t.HttpStatusCode.Value >= 500);

    private static double ComputePercentile(double[] sortedValues, double percentile)
    {
        if (sortedValues.Length == 0) return 0.0;
        if (sortedValues.Length == 1) return Math.Round(sortedValues[0], 2);
        var rank = (percentile / 100.0) * (sortedValues.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        if (lower == upper) return Math.Round(sortedValues[lower], 2);
        return Math.Round(sortedValues[lower] + (rank - lower) * (sortedValues[upper] - sortedValues[lower]), 2);
    }
}
