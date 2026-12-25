using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Utils;

namespace RuntimeLens.Storage;

/// <summary>
/// Shared filtering, sorting, pagination, and default dashboard template engine used across storage providers.
/// </summary>
public static class TraceQueryEngine
{
    /// <summary>Largest page size accepted by all stores.</summary>
    public const int MaxPageSize = 1000;

    internal static int ClampPageSize(int pageSize) => Math.Max(1, Math.Min(MaxPageSize, pageSize));

    public static PagedQueryResult<TraceSnapshot> QueryTraces(IEnumerable<TraceSnapshot> source, TraceQueryOptions? queryOptions)
    {
        queryOptions ??= new TraceQueryOptions();
        var page = Math.Max(1, queryOptions.Page);
        var pageSize = ClampPageSize(queryOptions.PageSize);

        var matches = source.Where(s => MatchesFilter(s, queryOptions)).ToList();

        // Without a search text or category, list units of work (requests, consumed messages, background roots) instead of
        // every nested operation. Standalone operations are shown when nothing else exists.
        if (!queryOptions.IncludeChildSpans && string.IsNullOrWhiteSpace(queryOptions.Query) && !HasDependencyFilter(queryOptions) && string.IsNullOrWhiteSpace(queryOptions.Category))
        {
            var entries = matches.Where(s => s.IsEntrySpan()).ToList();
            if (entries.Count > 0) matches = entries;
        }

        Comparison<TraceSnapshot> comparison = queryOptions.SortBy?.ToLowerInvariant() switch
        {
            "duration" => static (a, b) => a.DurationMs.CompareTo(b.DurationMs),
            "memory" => static (a, b) => a.MemoryAllocatedBytes.CompareTo(b.MemoryAllocatedBytes),
            _ => static (a, b) => a.StartTimestampUtc.CompareTo(b.StartTimestampUtc)
        };
        var direction = queryOptions.SortDescending ? -1 : 1;
        matches.Sort((a, b) =>
        {
            var result = comparison(a, b) * direction;
            return result != 0 ? result : string.CompareOrdinal(a.SpanId, b.SpanId);
        });

        return new PagedQueryResult<TraceSnapshot>
        {
            Items = matches.Skip((int)Math.Min(int.MaxValue, (page - 1L) * pageSize)).Take(pageSize).ToList(),
            TotalCount = matches.Count,
            Page = page,
            PageSize = pageSize
        };
    }

    internal static bool HasDependencyFilter(TraceQueryOptions options)
        => !string.IsNullOrWhiteSpace(options.DependencySystem) || !string.IsNullOrWhiteSpace(options.DependencyTarget);

    private static bool MatchesFilter(TraceSnapshot s, TraceQueryOptions o)
    {
        if (o.FromUtc.HasValue && s.StartTimestampUtc < o.FromUtc.Value) return false;
        if (o.ToUtc.HasValue && s.StartTimestampUtc > o.ToUtc.Value) return false;
        if (!EqualsFilter(s.ServiceName, o.ServiceName) || !EqualsFilter(s.Environment, o.Environment) || !EqualsFilter(s.InstanceId, o.InstanceId)) return false;
        if (!EqualsFilter(s.Category, o.Category)) return false;
        if (!RollupFilter.IsAllowed(s.ServiceName, o.AllowedServices)) return false;
        if (o.OnlySlow && s.DurationMs < o.SlowThresholdMs) return false;
        if (o.OnlyErrors && !s.IsError()) return false;
        if (!string.IsNullOrWhiteSpace(o.DependencySystem) && (s.Dependency is null || !EqualsFilter(s.Dependency.System, o.DependencySystem))) return false;
        if (!string.IsNullOrWhiteSpace(o.DependencyTarget) && (s.Dependency is null || !EqualsFilter(s.Dependency.Target, o.DependencyTarget))) return false;

        if (!string.IsNullOrWhiteSpace(o.Endpoint))
        {
            var endpoint = o.Endpoint.Trim();
            if (!s.Endpoint.Equals(endpoint, StringComparison.OrdinalIgnoreCase) && !RuntimeHelper.ContainsIgnoreCase(s.OperationName, endpoint)) return false;
        }

        return string.IsNullOrWhiteSpace(o.Query) || MatchesTraceQuery(s, o.Query.Trim());
    }

    private static bool EqualsFilter(string value, string? filter)
        => string.IsNullOrWhiteSpace(filter) || value.Equals(filter!.Trim(), StringComparison.OrdinalIgnoreCase);

    public static PagedQueryResult<LogRecord> QueryLogs(IEnumerable<LogRecord> source, LogQueryOptions? queryOptions)
    {
        queryOptions ??= new LogQueryOptions();
        var page = Math.Max(1, queryOptions.Page);
        var pageSize = ClampPageSize(queryOptions.PageSize);

        IEnumerable<LogRecord> filtered = source;

        if (queryOptions.AllowedServices != null)
            filtered = filtered.Where(l => RollupFilter.IsAllowed(l.ServiceName, queryOptions.AllowedServices));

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
            filtered = filtered.Where(l => l.TraceId.Equals(tid, StringComparison.OrdinalIgnoreCase));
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
               (s.HttpDetails != null && RuntimeHelper.ContainsIgnoreCase(s.HttpDetails.Url, q)) ||
               (s.RedisDetails != null && RuntimeHelper.ContainsIgnoreCase(s.RedisDetails.Key, q)) ||
               (s.Dependency != null && (RuntimeHelper.ContainsIgnoreCase(s.Dependency.Target, q) || RuntimeHelper.ContainsIgnoreCase(s.Dependency.Name, q) || RuntimeHelper.ContainsIgnoreCase(s.Dependency.System, q))) ||
               s.Tags.Any(t => RuntimeHelper.ContainsIgnoreCase(t.Key, q) || RuntimeHelper.ContainsIgnoreCase(t.Value, q));
    }

    internal static bool MatchesAlert(DiagnosticAlert alert, AlertQueryOptions options)
        => (!options.State.HasValue || alert.State == options.State.Value) &&
           (!options.Severity.HasValue || alert.Severity == options.Severity.Value) &&
           EqualsFilter(alert.RuleId, options.RuleId) &&
           EqualsFilter(alert.ServiceName, options.ServiceName) &&
           EqualsFilter(alert.Environment, options.Environment) &&
           EqualsFilter(alert.InstanceId, options.InstanceId) &&
           RollupFilter.IsAllowed(alert.ServiceName, options.AllowedServices) &&
           (!options.FromUtc.HasValue || alert.TimestampUtc >= options.FromUtc.Value) &&
           (!options.ToUtc.HasValue || alert.TimestampUtc <= options.ToUtc.Value);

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
                    new() { Id = "w-throughput", Title = "Requests over Time", Type = WidgetType.StackedBar, DataSource = WidgetDataSource.ThroughputSeries, X = 6, Y = 1, W = 6, H = 2 },
                    new() { Id = "w-top-slow", Title = "Slowest Endpoints", Type = WidgetType.TopN, DataSource = WidgetDataSource.SlowestEndpoints, Limit = 6, X = 0, Y = 3, W = 4, H = 2 },
                    new() { Id = "w-lat-hist", Title = "Latency Distribution Histogram", Type = WidgetType.Histogram, DataSource = WidgetDataSource.LatencyHistogram, X = 4, Y = 3, W = 4, H = 2 },
                    new() { Id = "w-status-donut", Title = "HTTP Status Distribution", Type = WidgetType.DonutChart, DataSource = WidgetDataSource.StatusDistribution, X = 8, Y = 3, W = 4, H = 2 },
                    new() { Id = "w-recent-traces", Title = "Recent Root Traces", Type = WidgetType.TraceTimeline, DataSource = WidgetDataSource.RecentTraces, Limit = 40, X = 0, Y = 5, W = 12, H = 2 }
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
                    new() { Id = "w-gc-bar", Title = "GC Pause Time", Type = WidgetType.AreaChart, DataSource = WidgetDataSource.RuntimeGcSeries, X = 0, Y = 2, W = 6, H = 2 },
                    new() { Id = "w-dep-pie", Title = "Dependencies Breakdown", Type = WidgetType.TopN, DataSource = WidgetDataSource.DependencyBreakdown, X = 6, Y = 2, W = 6, H = 2 },
                    new() { Id = "w-logs-stream", Title = "Live Application Logs", Type = WidgetType.LogStream, DataSource = WidgetDataSource.RecentLogs, Limit = 15, X = 0, Y = 4, W = 12, H = 2 }
                }
            }
        };
    }
}
