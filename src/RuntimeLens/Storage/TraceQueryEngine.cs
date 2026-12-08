using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Utils;

namespace RuntimeLens.Storage;

/// <summary>
/// Shared filtering, sorting, pagination, and default dashboard template engine used across storage providers.
/// </summary>
public static class TraceQueryEngine
{
    public static PagedQueryResult<TraceSnapshot> QueryTraces(IEnumerable<TraceSnapshot> source, TraceQueryOptions? queryOptions)
    {
        queryOptions ??= new TraceQueryOptions();
        var page = Math.Max(1, queryOptions.Page);
        var pageSize = Math.Max(5, Math.Min(200, queryOptions.PageSize));

        IEnumerable<TraceSnapshot> filtered = source;

        if (queryOptions.FromUtc.HasValue)
            filtered = filtered.Where(s => s.StartTimestampUtc >= queryOptions.FromUtc.Value);

        if (queryOptions.ToUtc.HasValue)
            filtered = filtered.Where(s => s.StartTimestampUtc <= queryOptions.ToUtc.Value);

        if (!string.IsNullOrWhiteSpace(queryOptions.ServiceName))
        {
            var svc = queryOptions.ServiceName.Trim();
            filtered = filtered.Where(s => s.ServiceName.Equals(svc, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(queryOptions.Environment))
        {
            var env = queryOptions.Environment.Trim();
            filtered = filtered.Where(s => s.Environment.Equals(env, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(queryOptions.InstanceId))
        {
            var inst = queryOptions.InstanceId.Trim();
            filtered = filtered.Where(s => s.InstanceId.Equals(inst, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(queryOptions.Endpoint))
        {
            var ep = queryOptions.Endpoint.Trim();
            filtered = filtered.Where(s =>
                s.Endpoint.Equals(ep, StringComparison.OrdinalIgnoreCase) ||
                RuntimeHelper.ContainsIgnoreCase(s.OperationName, ep));
        }

        // 1. Text Search Filter (If no search text and no category specified, default to Root Spans unless IncludeChildSpans is set)
        if (!string.IsNullOrWhiteSpace(queryOptions.Query))
        {
            var q = queryOptions.Query.Trim();
            filtered = filtered.Where(s => MatchesTraceQuery(s, q));
        }
        else if (!queryOptions.IncludeChildSpans && string.IsNullOrWhiteSpace(queryOptions.Category))
        {
            var materialized = filtered.ToList();
            var roots = materialized.Where(s => string.IsNullOrEmpty(s.ParentSpanId)).ToList();
            filtered = roots.Count > 0 ? roots : materialized;
        }

        // 2. Category Filter
        if (!string.IsNullOrWhiteSpace(queryOptions.Category))
        {
            var cat = queryOptions.Category.Trim();
            filtered = filtered.Where(s => s.Category.Equals(cat, StringComparison.OrdinalIgnoreCase));
        }

        // 3. Slow Requests Filter
        if (queryOptions.OnlySlow)
        {
            filtered = filtered.Where(s => s.DurationMs >= queryOptions.SlowThresholdMs);
        }

        // 4. Errors Filter
        if (queryOptions.OnlyErrors)
        {
            filtered = filtered.Where(s => s.Exception != null || (s.HttpStatusCode.HasValue && s.HttpStatusCode.Value >= 500));
        }

        // 5. Sorting
        filtered = queryOptions.SortBy?.ToLowerInvariant() switch
        {
            "duration" => queryOptions.SortDescending ? filtered.OrderByDescending(s => s.DurationMs) : filtered.OrderBy(s => s.DurationMs),
            "memory" => queryOptions.SortDescending ? filtered.OrderByDescending(s => s.MemoryAllocatedBytes) : filtered.OrderBy(s => s.MemoryAllocatedBytes),
            _ => queryOptions.SortDescending ? filtered.OrderByDescending(s => s.StartTimestampUtc) : filtered.OrderBy(s => s.StartTimestampUtc)
        };

        var filteredList = filtered.ToList();
        var totalCount = filteredList.Count;
        var pagedItems = filteredList.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        return new PagedQueryResult<TraceSnapshot>
        {
            Items = pagedItems,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    public static PagedQueryResult<LogRecord> QueryLogs(IEnumerable<LogRecord> source, LogQueryOptions? queryOptions)
    {
        queryOptions ??= new LogQueryOptions();
        var page = Math.Max(1, queryOptions.Page);
        var pageSize = Math.Max(5, Math.Min(200, queryOptions.PageSize));

        IEnumerable<LogRecord> filtered = source;

        if (queryOptions.FromUtc.HasValue)
            filtered = filtered.Where(l => l.TimestampUtc >= queryOptions.FromUtc.Value);

        if (queryOptions.ToUtc.HasValue)
            filtered = filtered.Where(l => l.TimestampUtc <= queryOptions.ToUtc.Value);

        if (queryOptions.Severity.HasValue)
            filtered = filtered.Where(l => l.Severity == queryOptions.Severity.Value);
        else if (queryOptions.MinSeverity.HasValue)
            filtered = filtered.Where(l => l.Severity >= queryOptions.MinSeverity.Value);

        if (queryOptions.OnlyErrors)
            filtered = filtered.Where(l => l.Exception != null || l.Severity >= LogSeverity.Error);

        if (!string.IsNullOrWhiteSpace(queryOptions.Category))
        {
            var cat = queryOptions.Category.Trim();
            filtered = filtered.Where(l => RuntimeHelper.ContainsIgnoreCase(l.Category, cat));
        }

        if (!string.IsNullOrWhiteSpace(queryOptions.ServiceName))
        {
            var svc = queryOptions.ServiceName.Trim();
            filtered = filtered.Where(l => l.ServiceName.Equals(svc, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(queryOptions.Environment))
        {
            var env = queryOptions.Environment.Trim();
            filtered = filtered.Where(l => l.Environment.Equals(env, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(queryOptions.InstanceId))
        {
            var inst = queryOptions.InstanceId.Trim();
            filtered = filtered.Where(l => l.InstanceId.Equals(inst, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(queryOptions.TraceId))
        {
            var tid = queryOptions.TraceId.Trim();
            filtered = filtered.Where(l =>
                l.TraceId.Equals(tid, StringComparison.OrdinalIgnoreCase) ||
                l.CorrelationId.Equals(tid, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(queryOptions.CorrelationId))
        {
            var cid = queryOptions.CorrelationId.Trim();
            filtered = filtered.Where(l => l.CorrelationId.Equals(cid, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(queryOptions.Endpoint))
        {
            var ep = queryOptions.Endpoint.Trim();
            filtered = filtered.Where(l => RuntimeHelper.ContainsIgnoreCase(l.Endpoint, ep));
        }

        if (!string.IsNullOrWhiteSpace(queryOptions.Query))
        {
            var q = queryOptions.Query.Trim();
            filtered = filtered.Where(l =>
                RuntimeHelper.ContainsIgnoreCase(l.Message, q) ||
                RuntimeHelper.ContainsIgnoreCase(l.Category, q) ||
                l.TraceId.Equals(q, StringComparison.OrdinalIgnoreCase) ||
                l.CorrelationId.Equals(q, StringComparison.OrdinalIgnoreCase) ||
                RuntimeHelper.ContainsIgnoreCase(l.Endpoint, q) ||
                (l.Exception != null && (RuntimeHelper.ContainsIgnoreCase(l.Exception.Message, q) || RuntimeHelper.ContainsIgnoreCase(l.Exception.Type, q))) ||
                l.Properties.Any(p => RuntimeHelper.ContainsIgnoreCase(p.Key, q) || RuntimeHelper.ContainsIgnoreCase(p.Value, q)));
        }

        filtered = queryOptions.SortBy?.ToLowerInvariant() switch
        {
            "severity" => queryOptions.SortDescending ? filtered.OrderByDescending(l => l.Severity).ThenByDescending(l => l.TimestampUtc) : filtered.OrderBy(l => l.Severity).ThenBy(l => l.TimestampUtc),
            "category" => queryOptions.SortDescending ? filtered.OrderByDescending(l => l.Category) : filtered.OrderBy(l => l.Category),
            _ => queryOptions.SortDescending ? filtered.OrderByDescending(l => l.TimestampUtc) : filtered.OrderBy(l => l.TimestampUtc)
        };

        var list = filtered.ToList();
        var items = list.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        return new PagedQueryResult<LogRecord>
        {
            Items = items,
            TotalCount = list.Count,
            Page = page,
            PageSize = pageSize
        };
    }

    public static bool MatchesTraceQuery(TraceSnapshot s, string q)
    {
        return s.TraceId.Equals(q, StringComparison.OrdinalIgnoreCase) ||
               s.SpanId.Equals(q, StringComparison.OrdinalIgnoreCase) ||
               RuntimeHelper.ContainsIgnoreCase(s.OperationName, q) ||
               RuntimeHelper.ContainsIgnoreCase(s.Endpoint, q) ||
               RuntimeHelper.ContainsIgnoreCase(s.Category, q) ||
               RuntimeHelper.ContainsIgnoreCase(s.ServiceName, q) ||
               (s.Exception != null && (RuntimeHelper.ContainsIgnoreCase(s.Exception.Message, q) || RuntimeHelper.ContainsIgnoreCase(s.Exception.Type, q))) ||
               (s.SqlDetails != null && RuntimeHelper.ContainsIgnoreCase(s.SqlDetails.CommandText, q)) ||
               s.Tags.Any(t => RuntimeHelper.ContainsIgnoreCase(t.Key, q) || RuntimeHelper.ContainsIgnoreCase(t.Value, q));
    }

    public static List<DashboardDefinition> CreateDefaultDashboards()
    {
        var now = DateTime.UtcNow;
        return new List<DashboardDefinition>
        {
            new()
            {
                Id = "default-apm-overview",
                SchemaVersion = 1,
                Name = "Application Performance Overview",
                Description = "Real-time HTTP throughput, latency percentiles, status breakdown, slowest endpoints, and live traces.",
                SortOrder = 0,
                IsDefault = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                Widgets = new List<DashboardWidgetDefinition>
                {
                    new() { Id = "w-kpi-rps", Title = "Throughput & Latency", Type = WidgetType.StatPanel, DataSource = WidgetDataSource.OverviewKpis, X = 0, Y = 0, W = 12, H = 1 },
                    new() { Id = "w-lat-area", Title = "Request Latency Trend", Type = WidgetType.AreaChart, DataSource = WidgetDataSource.LatencySeries, X = 0, Y = 1, W = 6, H = 2 },
                    new() { Id = "w-status-donut", Title = "HTTP Status Distribution", Type = WidgetType.DonutChart, DataSource = WidgetDataSource.StatusDistribution, X = 6, Y = 1, W = 6, H = 2 },
                    new() { Id = "w-top-slow", Title = "Slowest Endpoints", Type = WidgetType.TopN, DataSource = WidgetDataSource.SlowestEndpoints, Limit = 6, X = 0, Y = 3, W = 6, H = 2 },
                    new() { Id = "w-lat-hist", Title = "Latency Distribution Histogram", Type = WidgetType.Histogram, DataSource = WidgetDataSource.LatencyHistogram, X = 6, Y = 3, W = 6, H = 2 },
                    new() { Id = "w-recent-traces", Title = "Recent Root Traces", Type = WidgetType.TraceTimeline, DataSource = WidgetDataSource.RecentTraces, Limit = 24, X = 0, Y = 5, W = 12, H = 2 }
                }
            },
            new()
            {
                Id = "default-runtime-health",
                SchemaVersion = 1,
                Name = ".NET Runtime & Diagnostics",
                Description = "CPU utilization, managed heap & working set memory, GC activity, ThreadPool pressure, and live error logs.",
                SortOrder = 1,
                IsDefault = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                Widgets = new List<DashboardWidgetDefinition>
                {
                    new() { Id = "w-cpu-gauge", Title = "CPU Usage (%)", Type = WidgetType.Gauge, DataSource = WidgetDataSource.RuntimeCpuSeries, WarningThreshold = 70, CriticalThreshold = 85, X = 0, Y = 0, W = 4, H = 2 },
                    new() { Id = "w-mem-line", Title = "Memory Usage (MB)", Type = WidgetType.LineChart, DataSource = WidgetDataSource.RuntimeMemorySeries, X = 4, Y = 0, W = 8, H = 2 },
                    new() { Id = "w-gc-bar", Title = "GC & ThreadPool Activity", Type = WidgetType.BarChart, DataSource = WidgetDataSource.RuntimeGcSeries, X = 0, Y = 2, W = 6, H = 2 },
                    new() { Id = "w-dep-pie", Title = "Dependencies Breakdown", Type = WidgetType.PieChart, DataSource = WidgetDataSource.DependencyBreakdown, X = 6, Y = 2, W = 6, H = 2 },
                    new() { Id = "w-logs-stream", Title = "Live Application Logs", Type = WidgetType.LogStream, DataSource = WidgetDataSource.RecentLogs, Limit = 15, X = 0, Y = 4, W = 12, H = 2 }
                }
            }
        };
    }
}
