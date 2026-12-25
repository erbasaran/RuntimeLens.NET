using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Dashboard.Analytics;
using RuntimeLens.Dashboard.Security;
using RuntimeLens.Exporters;
using RuntimeLens.Storage;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens.Dashboard.Middleware;

// Traces, logs, metrics, runtime, and aggregated views.
public sealed partial class RuntimeLensDashboardMiddleware
{
    private const int MaxExportRows = 50_000;
    private const int ExportPageSize = 1000;
    private const int MaxTraceSpans = 2000;
    private const int MaxCorrelatedLogs = 500;

    /// <summary>What the frame around every view shows: the version, the number of open alerts, and the values to filter by.</summary>
    private async Task HandleStatusApiAsync(HttpContext context)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        await WriteJsonAsync(context, new
        {
            version = RuntimeLensActivityContext.Source.Version,
            storageMode = _store.ProviderName,
            activeAlerts = (await GetActiveAlertsAsync(scope, context.RequestAborted).ConfigureAwait(false)).Count,
            dimensions = await _analytics.GetDimensionsAsync(scope.AllowedServices, context.RequestAborted).ConfigureAwait(false)
        }).ConfigureAwait(false);
    }

    private async Task HandleOverviewApiAsync(HttpContext context)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var ct = context.RequestAborted;
        var slowThresholdMs = _runtimeOptions.Filters.SlowRequestThresholdMs;

        var data = await _analytics.LoadAsync(scope, ct).ConfigureAwait(false);
        var previous = await _analytics.LoadPreviousAsync(scope, data, ct).ConfigureAwait(false);
        var failed = await QueryTracesAsync(scope, data.ToUtc, o => { o.OnlyErrors = true; o.PageSize = 12; }, ct).ConfigureAwait(false);

        var entries = data.Entries.ToList();
        var stats = RollupStats.From(entries);
        var operations = _analytics.GetOperations(data);
        var activeAlerts = await GetActiveAlertsAsync(scope, ct).ConfigureAwait(false);

        await WriteJsonAsync(context, new
        {
            fromUtc = data.FromUtc,
            toUtc = data.ToUtc,
            totalTraces = stats.Count,
            successCount = stats.Count - stats.Errors,
            rps = Math.Round(stats.Count / data.Seconds, 3),
            avgLatencyMs = RollupStats.Round(stats.AverageMs),
            p50LatencyMs = RollupStats.Round(stats.Percentile(50)),
            p95LatencyMs = RollupStats.Round(stats.Percentile(95)),
            p99LatencyMs = RollupStats.Round(stats.Percentile(99)),
            maxLatencyMs = RollupStats.Round(stats.MaxMs),
            activeAlerts = activeAlerts.Count,
            memoryAllocatedBytes = stats.MemoryBytes,
            errorCount = stats.Errors,
            errorRatePercent = RollupStats.Round(stats.ErrorRatePercent),
            exceptionCount = TelemetryAnalytics.GetExceptions(data).Sum(e => e.Count),
            slowCount = stats.CountAbove(slowThresholdMs),
            slowThresholdMs,
            previous = previous is null ? null : CreateReference(previous),
            series = TelemetryAnalytics.CreateSeries(entries, data.FromUtc, data.ToUtc, ReadSeriesPoints(context)),
            categoryBreakdown = data.Rows
                .GroupBy(r => r.Category, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Category: g.First().Category, Stats: RollupStats.From(g)))
                .OrderByDescending(g => g.Stats.Count)
                .Select(g => new { category = g.Category, count = g.Stats.Count, avgLatencyMs = RollupStats.Round(g.Stats.AverageMs), errorCount = g.Stats.Errors }),
            topSlowOperations = operations.OrderByDescending(o => o.P95LatencyMs).Take(6),
            topBusiestOperations = operations.OrderByDescending(o => o.Count).Take(6),
            recentErrors = failed.Items.Select(MapTraceListItem),
            recentAlerts = activeAlerts.Take(5).Select(MapAlertDto),
            runtime = CreateRuntimeSummary(),
            pipelineStats = _engine.GetPipelineStats()
        }).ConfigureAwait(false);
    }

    /// <summary>Intervals a chart asks for with <c>points</c>. Wide charts have room for more of them.</summary>
    private static int ReadSeriesPoints(HttpContext context)
        => int.TryParse(context.Request.Query["points"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var points) ? Math.Clamp(points, 20, 240) : 60;

    private static object? CreateReference(AnalyticsData previous)
    {
        var stats = RollupStats.From(previous.Entries);
        return stats.Count == 0 ? null : new
        {
            totalTraces = stats.Count,
            rps = Math.Round(stats.Count / previous.Seconds, 3),
            avgLatencyMs = RollupStats.Round(stats.AverageMs),
            p95LatencyMs = RollupStats.Round(stats.Percentile(95)),
            errorCount = stats.Errors,
            errorRatePercent = RollupStats.Round(stats.ErrorRatePercent)
        };
    }

    private object CreateRuntimeSummary()
    {
        var live = CollectLiveSnapshot();
        return new
        {
            cpuUsagePercent = live.CpuUsagePercent,
            gcHeapBytes = live.ManagedHeapBytes,
            workingSetBytes = live.WorkingSetBytes,
            privateMemoryBytes = live.PrivateMemoryBytes,
            allocationRateBytesPerSec = live.AllocationRateBytesPerSec,
            gen0Collections = live.Gen0Collections,
            gen1Collections = live.Gen1Collections,
            gen2Collections = live.Gen2Collections,
            lohSizeBytes = live.LohSizeBytes,
            gcPauseTimePercentage = live.GcPauseTimePercentage,
            threadCount = live.ThreadPoolWorkerThreads,
            completionPortThreads = live.ThreadPoolCompletionPortThreads,
            pendingWorkItems = live.ThreadPoolQueueLength,
            processExceptionCount = live.ExceptionCount,
            uptimeSeconds = live.UptimeSeconds,
            frameworkDescription = live.FrameworkDescription,
            osDescription = live.OsDescription,
            processorCount = live.ProcessorCount,
            serviceName = _runtimeOptions.ServiceName,
            storageMode = _store.ProviderName,
            samplingRate = _runtimeOptions.Sampling.Rate
        };
    }

    private RuntimeMetricsSnapshot CollectLiveSnapshot()
        => _runtimeCollector?.Collect() ?? new RuntimeMetricsSnapshot
        {
            ServiceName = _runtimeOptions.ServiceName ?? string.Empty,
            Environment = _runtimeOptions.Environment,
            InstanceId = _runtimeOptions.InstanceId,
            WorkingSetBytes = Environment.WorkingSet,
            ManagedHeapBytes = GC.GetTotalMemory(false),
            Gen0Collections = GC.CollectionCount(0),
            Gen1Collections = GC.CollectionCount(1),
            Gen2Collections = GC.CollectionCount(2),
            ThreadPoolWorkerThreads = ThreadPool.ThreadCount,
            ThreadPoolQueueLength = ThreadPool.PendingWorkItemCount,
            UptimeSeconds = Math.Max(0, (long)(DateTime.UtcNow - _startedAtUtc).TotalSeconds),
            FrameworkDescription = RuntimeInformation.FrameworkDescription,
            OsDescription = RuntimeInformation.OSDescription,
            ProcessorCount = Environment.ProcessorCount
        };

    private async Task HandleTopologyApiAsync(HttpContext context)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var alerts = await GetActiveAlertsAsync(scope with { Service = string.Empty }, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, await _analytics.GetTopologyAsync(scope, alerts, context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private Task<PagedQueryResult<TraceSnapshot>> QueryTracesAsync(AnalyticsScope scope, DateTime? toUtc, Action<TraceQueryOptions> configure, CancellationToken cancellationToken)
    {
        var options = new TraceQueryOptions
        {
            FromUtc = scope.FromUtc,
            ToUtc = toUtc,
            ServiceName = scope.Service,
            Environment = scope.Environment,
            InstanceId = scope.Instance,
            AllowedServices = scope.AllowedServices,
            SlowThresholdMs = _runtimeOptions.Filters.SlowRequestThresholdMs
        };
        configure(options);
        return scope.IsEmpty
            ? Task.FromResult(new PagedQueryResult<TraceSnapshot> { Page = options.Page, PageSize = options.PageSize })
            : _store.QueryTracesAsync(options, cancellationToken).AsTask();
    }

    private static void ApplyTraceFilters(HttpContext context, TraceQueryOptions options)
    {
        var q = context.Request.Query;
        options.Query = q["query"].ToString().Trim();
        options.Category = q["category"].ToString().Trim();
        options.Endpoint = q["endpoint"].ToString().Trim();
        options.DependencySystem = q["dependencySystem"].ToString().Trim();
        options.DependencyTarget = q["dependencyTarget"].ToString().Trim();
        options.IncludeChildSpans = QueryFlag(context, "includeChildren");
        options.OnlySlow = QueryFlag(context, "onlySlow");
        options.OnlyErrors = QueryFlag(context, "onlyErrors");
        options.SortBy = string.IsNullOrWhiteSpace(q["sortBy"]) ? "Date" : q["sortBy"].ToString();
        options.SortDescending = !bool.TryParse(q["sortDesc"], out var descending) || descending;
    }

    private async Task HandleTracesApiAsync(HttpContext context)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var result = await QueryTracesAsync(scope, scope.ToUtc, options =>
        {
            ApplyTraceFilters(context, options);
            options.Page = QueryInt(context, "page", 1, 1, 1_000_000);
            options.PageSize = QueryInt(context, "pageSize", 25, 1, 200);
        }, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, MapPage(result, MapTraceListItem)).ConfigureAwait(false);
    }

    private static object MapPage<T>(PagedQueryResult<T> page, Func<T, object> map) => new
    {
        items = page.Items.Select(map),
        totalCount = page.TotalCount,
        isTotalCapped = page.IsTotalCapped,
        page = page.Page,
        pageSize = page.PageSize,
        totalPages = page.TotalPages
    };

    /// <summary>Lists carry what a table row shows; call trees, statements, and stack traces are loaded with the selected trace.</summary>
    private object MapTraceListItem(TraceSnapshot span) => new
    {
        traceId = span.TraceId,
        spanId = span.SpanId,
        parentSpanId = span.ParentSpanId,
        operationName = span.OperationName,
        endpoint = span.Endpoint,
        category = span.Category,
        kind = span.Kind.ToString(),
        isEntry = span.IsEntrySpan(),
        serviceName = span.ServiceName,
        environment = span.Environment,
        instanceId = span.InstanceId,
        httpStatusCode = span.HttpStatusCode ?? span.HttpDetails?.StatusCode,
        startTimestampUtc = span.StartTimestampUtc,
        durationMs = Math.Round(span.DurationMs, 3),
        memoryAllocatedBytes = span.MemoryAllocatedBytes,
        hasError = span.IsError(),
        isSlow = span.DurationMs >= (span.Dependency is { } dependency && !span.IsEntrySpan() ? _analytics.GetSlowThreshold(dependency.Type) : _runtimeOptions.Filters.SlowRequestThresholdMs),
        dependency = span.Dependency,
        detail = GetDetailLine(span),
        exceptionType = span.Exception?.Type ?? string.Empty,
        errorMessage = RuntimeHelper.Truncate(GetErrorMessage(span), 300)
    };

    /// <summary>The one line that tells what a call did: the statement, the address, the command, or the message destination.</summary>
    private static string GetDetailLine(TraceSnapshot span)
    {
        var detail = span switch
        {
            { SqlDetails.CommandText.Length: > 0 } => span.SqlDetails.CommandText,
            { HttpDetails: { IsOutgoing: true, Url.Length: > 0 } } => span.HttpDetails.Url,
            { RedisDetails: { } redis } => string.IsNullOrEmpty(redis.Key) ? redis.Command : $"{redis.Command} {redis.Key}",
            { MessagingDetails: { } messaging } => $"{messaging.Operation} {messaging.Destination}",
            _ => string.Empty
        };
        return RuntimeHelper.Truncate(detail, 300);
    }

    private static string GetErrorMessage(TraceSnapshot span)
    {
        string?[] candidates = [span.Exception?.Message, span.SqlDetails?.ErrorMessage, span.HttpDetails?.ErrorMessage, span.RedisDetails?.ErrorMessage, span.MessagingDetails?.ErrorMessage];
        return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c)) ?? string.Empty;
    }

    private async Task HandleTraceByIdApiAsync(HttpContext context, string id)
    {
        var ct = context.RequestAborted;
        var snapshot = await _store.GetTraceByIdAsync(id, ct).ConfigureAwait(false);
        if (snapshot is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "The trace does not exist or is no longer stored.").ConfigureAwait(false);
            return;
        }

        if (!DashboardAuthService.IsServiceAllowed(context.User, snapshot.ServiceName))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Access to this service's trace is not permitted for your account.").ConfigureAwait(false);
            return;
        }

        var allowed = DashboardAuthService.GetAllowedServices(context.User);
        var spans = await _store.GetTraceSpansAsync(snapshot.TraceId, ct).ConfigureAwait(false);
        var visible = allowed is null ? spans : spans.Where(s => allowed.Contains(s.ServiceName)).ToList();
        // Only the days of the trace have to be searched for its logs. Background work may still write some after the last span.
        var origin = spans.Count > 0 ? spans : [snapshot];
        var logs = await _store.QueryLogsAsync(new LogQueryOptions
        {
            TraceId = snapshot.TraceId,
            FromUtc = origin.Min(s => s.StartTimestampUtc).AddMinutes(-5),
            ToUtc = origin.Max(s => s.StartTimestampUtc.AddMilliseconds(s.DurationMs)).AddHours(1),
            AllowedServices = allowed,
            SortDescending = false,
            PageSize = MaxCorrelatedLogs
        }, ct).ConfigureAwait(false);

        await WriteJsonAsync(context, new
        {
            traceId = snapshot.TraceId,
            spanId = snapshot.SpanId,
            parentSpanId = snapshot.ParentSpanId,
            operationName = snapshot.OperationName,
            category = snapshot.Category,
            kind = snapshot.Kind,
            isEntry = snapshot.IsEntrySpan(),
            hasError = snapshot.IsError(),
            serviceName = snapshot.ServiceName,
            environment = snapshot.Environment,
            instanceId = snapshot.InstanceId,
            endpoint = snapshot.Endpoint,
            httpStatusCode = snapshot.HttpStatusCode,
            startTimestampUtc = snapshot.StartTimestampUtc,
            durationMs = snapshot.DurationMs,
            memoryAllocatedBytes = snapshot.MemoryAllocatedBytes,
            gen0Collections = snapshot.Gen0Collections,
            gen1Collections = snapshot.Gen1Collections,
            gen2Collections = snapshot.Gen2Collections,
            threadId = snapshot.ThreadId,
            threadName = snapshot.ThreadName,
            exception = snapshot.Exception,
            sqlDetails = snapshot.SqlDetails,
            httpDetails = snapshot.HttpDetails,
            redisDetails = snapshot.RedisDetails,
            messagingDetails = snapshot.MessagingDetails,
            dependency = snapshot.Dependency,
            callTree = snapshot.CallTree,
            tags = snapshot.Tags,
            metrics = snapshot.Metrics,
            logs = snapshot.Logs,
            baggage = snapshot.Baggage,
            totalSpanCount = visible.Count,
            spans = visible.Take(MaxTraceSpans),
            correlatedLogs = logs.Items
        }).ConfigureAwait(false);
    }

    private static LogQueryOptions CreateLogQuery(HttpContext context, AnalyticsScope scope)
    {
        var q = context.Request.Query;
        return new LogQueryOptions
        {
            Query = q["query"].ToString().Trim(),
            Severity = Enum.TryParse<LogSeverity>(q["severity"].ToString(), true, out var severity) ? severity : null,
            MinSeverity = Enum.TryParse<LogSeverity>(q["minSeverity"].ToString(), true, out var minimum) ? minimum : null,
            Category = q["category"].ToString().Trim(),
            TraceId = q["traceId"].ToString().Trim(),
            CorrelationId = q["correlationId"].ToString().Trim(),
            Endpoint = q["endpoint"].ToString().Trim(),
            OnlyErrors = QueryFlag(context, "onlyErrors"),
            FromUtc = scope.FromUtc,
            ToUtc = scope.ToUtc,
            ServiceName = scope.Service,
            Environment = scope.Environment,
            InstanceId = scope.Instance,
            AllowedServices = scope.AllowedServices,
            SortBy = string.IsNullOrWhiteSpace(q["sortBy"]) ? "Timestamp" : q["sortBy"].ToString(),
            SortDescending = !bool.TryParse(q["sortDesc"], out var descending) || descending
        };
    }

    private async Task HandleLogsApiAsync(HttpContext context)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var options = CreateLogQuery(context, scope);
        options.Page = QueryInt(context, "page", 1, 1, 1_000_000);
        options.PageSize = QueryInt(context, "pageSize", 50, 1, 200);

        var result = scope.IsEmpty
            ? new PagedQueryResult<LogRecord> { Page = options.Page, PageSize = options.PageSize }
            : await _store.QueryLogsAsync(options, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleLogStreamSseAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var allowedServices = DashboardAuthService.GetAllowedServices(context.User);
        context.Response.Headers["Cache-Control"] = "no-cache, no-transform";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        context.Response.ContentType = "text/event-stream; charset=utf-8";

        if (_engine is not RuntimeLensEngine coreEngine)
        {
            await context.Response.WriteAsync(": live stream unavailable\n\n", ct).ConfigureAwait(false);
            return;
        }

        var channel = Channel.CreateBounded<LogRecord>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        using var subscription = coreEngine.SubscribeToLogs(record =>
        {
            if (allowedServices is null || (!string.IsNullOrWhiteSpace(record.ServiceName) && allowedServices.Contains(record.ServiceName)))
            {
                channel.Writer.TryWrite(record);
            }
        });

        // The event name lets the client distinguish an established stream from a proxy that only accepted the connection.
        await context.Response.WriteAsync("retry: 3000\nevent: ready\ndata: {}\n\n", ct).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(ct).ConfigureAwait(false);

        Task<bool>? pendingRead = null;
        while (!ct.IsCancellationRequested)
        {
            pendingRead ??= channel.Reader.WaitToReadAsync(ct).AsTask();
            using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var winner = await Task.WhenAny(pendingRead, Task.Delay(TimeSpan.FromSeconds(15), heartbeat.Token)).ConfigureAwait(false);
            await heartbeat.CancelAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            if (winner == pendingRead)
            {
                pendingRead = null;
                while (channel.Reader.TryRead(out var record))
                {
                    await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(record, ApiJsonOptions)}\n\n", ct).ConfigureAwait(false);
                }
            }
            else
            {
                await context.Response.WriteAsync("event: ping\ndata: {}\n\n", ct).ConfigureAwait(false);
            }
            await context.Response.Body.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task HandleApmEndpointsApiAsync(HttpContext context)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var data = await _analytics.LoadAsync(scope, context.RequestAborted).ConfigureAwait(false);
        var entries = data.Entries.ToList();
        var stats = RollupStats.From(entries);

        await WriteJsonAsync(context, new
        {
            fromUtc = data.FromUtc,
            toUtc = data.ToUtc,
            totalRequests = stats.Count,
            rps = Math.Round(stats.Count / data.Seconds, 3),
            avgLatencyMs = RollupStats.Round(stats.AverageMs),
            p50LatencyMs = RollupStats.Round(stats.Percentile(50)),
            p95LatencyMs = RollupStats.Round(stats.Percentile(95)),
            p99LatencyMs = RollupStats.Round(stats.Percentile(99)),
            errorRatePercent = RollupStats.Round(stats.ErrorRatePercent),
            statusDistribution = new
            {
                s2xx = CountStatus(entries, 200),
                s3xx = CountStatus(entries, 300),
                s4xx = CountStatus(entries, 400),
                s5xx = CountStatus(entries, 500)
            },
            series = TelemetryAnalytics.CreateSeries(entries, data.FromUtc, data.ToUtc, ReadSeriesPoints(context)),
            endpoints = _analytics.GetOperations(data, perService: true).Take(500).Select(o => new
            {
                endpoint = o.OperationName,
                category = o.Category,
                kind = o.Kind,
                serviceName = o.ServiceName,
                count = o.Count,
                rps = o.Rps,
                errorCount = o.ErrorCount,
                errorRatePercent = o.ErrorRatePercent,
                slowCount = o.SlowCount,
                avgLatencyMs = o.AvgLatencyMs,
                p50LatencyMs = o.P50LatencyMs,
                p95LatencyMs = o.P95LatencyMs,
                p99LatencyMs = o.P99LatencyMs,
                maxLatencyMs = o.MaxLatencyMs,
                avgMemoryBytes = o.AvgMemoryBytes,
                impactPercent = o.ImpactPercent
            })
        }).ConfigureAwait(false);
    }

    /// <summary>Requests that failed before a status was set ended with a server error.</summary>
    internal static long CountStatus(IEnumerable<SpanRollup> entries, int statusClass)
        => entries.Where(r => r.Kind == TelemetrySpanKind.Server && (r.StatusCode > 0 ? r.StatusCode : r.ErrorCount > 0 ? 500 : 200) / 100 == statusClass / 100).Sum(r => r.Count);

    private async Task HandleDependenciesApiAsync(HttpContext context)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var data = await _analytics.LoadAsync(scope, context.RequestAborted).ConfigureAwait(false);
        var calls = data.Rows.Where(r => r.DependencySystem.Length > 0).ToList();

        await WriteJsonAsync(context, new
        {
            fromUtc = data.FromUtc,
            toUtc = data.ToUtc,
            types = calls
                .GroupBy(r => r.DependencyType, StringComparer.Ordinal)
                .Select(g => (Type: g.Key, Stats: RollupStats.From(g)))
                .OrderByDescending(g => g.Stats.TotalMs)
                .Select(g => new
                {
                    type = g.Type,
                    count = g.Stats.Count,
                    errorCount = g.Stats.Errors,
                    errorRatePercent = RollupStats.Round(g.Stats.ErrorRatePercent),
                    slowCount = g.Stats.CountAbove(_analytics.GetSlowThreshold(g.Type)),
                    slowThresholdMs = _analytics.GetSlowThreshold(g.Type),
                    avgLatencyMs = RollupStats.Round(g.Stats.AverageMs),
                    p95LatencyMs = RollupStats.Round(g.Stats.Percentile(95))
                }),
            series = TelemetryAnalytics.CreateSeries(calls, data.FromUtc, data.ToUtc, ReadSeriesPoints(context)),
            dependencies = _analytics.GetDependencies(data)
        }).ConfigureAwait(false);
    }

    private async Task HandleMetricsApiAsync(HttpContext context)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var ct = context.RequestAborted;
        var latest = _engine.Metrics.GetLatestSnapshots()
            .Where(m => IsInScope(scope, m.ServiceName, m.Environment, m.InstanceId))
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var stored = scope.IsEmpty ? [] : await _store.GetMetricNamesAsync(scope.AllowedServices, ct).ConfigureAwait(false);
        var names = stored.Union(latest.Select(m => m.Name), StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

        var requested = context.Request.Query["name"].ToString().Trim();
        var selected = requested.Length > 0 ? requested : names.FirstOrDefault() ?? string.Empty;
        var points = scope.IsEmpty || selected.Length == 0 ? [] : await MetricSeriesBuilder.ReadAsync(_store, selected, scope, ct).ConfigureAwait(false);
        await WriteJsonAsync(context, new
        {
            names,
            selected,
            unit = points.LastOrDefault()?.Unit ?? string.Empty,
            type = points.LastOrDefault()?.Type,
            latest,
            series = MetricSeriesBuilder.Build(points)
        }).ConfigureAwait(false);
    }

    private static bool IsInScope(AnalyticsScope scope, string service, string environment, string instance)
        => (scope.Service.Length == 0 || scope.Service.Equals(service, StringComparison.OrdinalIgnoreCase)) &&
           (scope.Environment.Length == 0 || scope.Environment.Equals(environment, StringComparison.OrdinalIgnoreCase)) &&
           (scope.Instance.Length == 0 || scope.Instance.Equals(instance, StringComparison.OrdinalIgnoreCase)) &&
           (scope.AllowedServices is null || scope.AllowedServices.Contains(service, StringComparer.OrdinalIgnoreCase));

    private async Task HandleRuntimeApiAsync(HttpContext context)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var history = new List<RuntimeMetricsSnapshot>();

        // Restricted accounts read each permitted service, because sampling all of them first could drop the permitted ones.
        var services = scope.Service.Length > 0 || scope.AllowedServices is null ? [scope.Service] : scope.AllowedServices.Take(20).ToArray();
        foreach (var service in services)
        {
            history.AddRange(await _store.GetRuntimeSnapshotsAsync(scope.SamplesFromUtc, scope.ToUtc, service, scope.Environment, scope.Instance, 1200, context.RequestAborted).ConfigureAwait(false));
        }

        var includesNow = scope.ToUtc is null || scope.ToUtc > DateTime.UtcNow.AddMinutes(-1);
        var host = includesNow && IsInScope(scope, _runtimeOptions.ServiceName, _runtimeOptions.Environment, _runtimeOptions.InstanceId) ? CollectLiveSnapshot() : null;
        if (host != null) history.Add(host);

        var instances = history
            .GroupBy(h => (Service: h.ServiceName.ToUpperInvariant(), Instance: h.InstanceId.ToUpperInvariant()))
            .Select(g => g.OrderBy(h => h.TimestampUtc).ToList())
            .OrderBy(g => g[^1].ServiceName, StringComparer.OrdinalIgnoreCase).ThenBy(g => g[^1].InstanceId, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { latest = g[^1], isHost = ReferenceEquals(g[^1], host), history = Thin(g, 240).Select(MapRuntimePoint) });

        await WriteJsonAsync(context, new { instances }).ConfigureAwait(false);
    }

    private static object MapRuntimePoint(RuntimeMetricsSnapshot s) => new
    {
        timestampUtc = s.TimestampUtc,
        cpuUsagePercent = RollupStats.Round(s.CpuUsagePercent),
        workingSetBytes = s.WorkingSetBytes,
        managedHeapBytes = s.ManagedHeapBytes,
        allocationRateBytesPerSec = Math.Round(s.AllocationRateBytesPerSec),
        gcPauseTimePercentage = RollupStats.Round(s.GcPauseTimePercentage),
        gen0Collections = s.Gen0Collections,
        gen1Collections = s.Gen1Collections,
        gen2Collections = s.Gen2Collections,
        threadPoolWorkerThreads = s.ThreadPoolWorkerThreads,
        threadPoolQueueLength = s.ThreadPoolQueueLength,
        exceptionCount = s.ExceptionCount
    };

    /// <summary>Keeps evenly distributed items including the newest one.</summary>
    private static IEnumerable<T> Thin<T>(List<T> items, int limit)
    {
        var stride = Math.Max(1, (int)Math.Ceiling((double)items.Count / limit));
        return items.Where((_, index) => (items.Count - 1 - index) % stride == 0);
    }

    private async Task HandleExceptionsApiAsync(HttpContext context)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var ct = context.RequestAborted;
        var data = await _analytics.LoadAsync(scope, ct).ConfigureAwait(false);
        var groups = TelemetryAnalytics.GetExceptions(data);

        var failed = await QueryTracesAsync(scope, data.ToUtc, o => { o.OnlyErrors = true; o.IncludeChildSpans = true; o.PageSize = 300; }, ct).ConfigureAwait(false);
        var samples = failed.Items.Where(s => s.Exception != null).ToList();

        // Rare failures can be older than the newest ones that were loaded above.
        var missing = groups.Where(g => !samples.Any(s => s.Exception!.Type.Equals(g.Type, StringComparison.OrdinalIgnoreCase))).Take(10).ToList();
        foreach (var group in missing)
        {
            var found = await QueryTracesAsync(scope, data.ToUtc, o => { o.OnlyErrors = true; o.IncludeChildSpans = true; o.Query = group.Type; o.PageSize = 5; }, ct).ConfigureAwait(false);
            samples.AddRange(found.Items.Where(s => s.Exception != null));
        }

        // An exception that passes through several spans is one occurrence; the innermost span is where it happened.
        var occurrences = samples
            .GroupBy(s => (s.TraceId, s.Exception!.Type, s.Exception.Message))
            .Select(g => g.OrderBy(s => s.IsEntrySpan()).ThenByDescending(s => s.StartTimestampUtc).First())
            .OrderByDescending(s => s.StartTimestampUtc)
            .ToList();

        await WriteJsonAsync(context, new
        {
            fromUtc = data.FromUtc,
            toUtc = data.ToUtc,
            totalExceptions = groups.Sum(g => g.Count),
            series = TelemetryAnalytics.CreateSeries(data.Entries.Where(r => r.ErrorCount > 0), data.FromUtc, data.ToUtc, ReadSeriesPoints(context)),
            groups = groups.Select(g =>
            {
                var newest = occurrences.FirstOrDefault(s => s.Exception!.Type.Equals(g.Type, StringComparison.OrdinalIgnoreCase));
                return new
                {
                    exceptionType = g.Type,
                    count = g.Count,
                    services = g.Services,
                    affectedEndpoints = g.Operations,
                    lastSeenUtc = newest?.StartTimestampUtc,
                    latestMessage = newest?.Exception?.Message ?? string.Empty,
                    latestTraceId = newest?.TraceId ?? string.Empty,
                    latestSpanId = newest?.SpanId ?? string.Empty
                };
            }),
            occurrences = occurrences.Take(100).Select(s => new
            {
                traceId = s.TraceId,
                spanId = s.SpanId,
                serviceName = s.ServiceName,
                operationName = s.OperationName,
                endpoint = s.Endpoint,
                category = s.Category,
                type = s.Exception!.Type,
                message = s.Exception.Message,
                stackTrace = s.Exception.StackTrace,
                timestampUtc = s.StartTimestampUtc
            })
        }).ConfigureAwait(false);
    }

    private async Task HandleGetServicesApiAsync(HttpContext context)
    {
        var dimensions = await _analytics.GetDimensionsAsync(DashboardAuthService.GetAllowedServices(context.User), context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, dimensions).ConfigureAwait(false);
    }

    private async Task HandleCompareApiAsync(HttpContext context)
    {
        var baseId = context.Request.Query["baseId"].ToString();
        var targetId = context.Request.Query["targetId"].ToString();
        if (string.IsNullOrWhiteSpace(baseId) || string.IsNullOrWhiteSpace(targetId))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Both baseId and targetId are required.").ConfigureAwait(false);
            return;
        }

        var baseSnapshot = await _store.GetTraceByIdAsync(baseId, context.RequestAborted).ConfigureAwait(false);
        var targetSnapshot = await _store.GetTraceByIdAsync(targetId, context.RequestAborted).ConfigureAwait(false);
        if (baseSnapshot is null || targetSnapshot is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "One or both trace snapshots could not be found.").ConfigureAwait(false);
            return;
        }

        if (!DashboardAuthService.IsServiceAllowed(context.User, baseSnapshot.ServiceName) ||
            !DashboardAuthService.IsServiceAllowed(context.User, targetSnapshot.ServiceName))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Access to one or both selected traces is not permitted for your account.").ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(context, new
        {
            comparison = SnapshotComparer.Compare(baseSnapshot, targetSnapshot),
            baseTrace = MapCompareSide(baseSnapshot),
            targetTrace = MapCompareSide(targetSnapshot)
        }).ConfigureAwait(false);
    }

    private static object MapCompareSide(TraceSnapshot snap) => new
    {
        traceId = snap.TraceId,
        spanId = snap.SpanId,
        operationName = snap.OperationName,
        endpoint = snap.Endpoint,
        serviceName = snap.ServiceName,
        category = snap.Category,
        durationMs = snap.DurationMs,
        memoryAllocatedBytes = snap.MemoryAllocatedBytes,
        gen0Collections = snap.Gen0Collections,
        gen1Collections = snap.Gen1Collections,
        gen2Collections = snap.Gen2Collections,
        hasError = snap.IsError(),
        startTimestampUtc = snap.StartTimestampUtc
    };

    /// <summary>Loads all pages of a query up to the export limit. The range end is fixed so that new data does not shift the pages.</summary>
    private static async Task<List<T>> LoadAllAsync<T>(Func<int, Task<PagedQueryResult<T>>> queryPage)
    {
        var items = new List<T>();
        for (var page = 1; items.Count < MaxExportRows; page++)
        {
            var result = await queryPage(page).ConfigureAwait(false);
            items.AddRange(result.Items);
            if (result.Items.Count < ExportPageSize) break;
        }
        return items;
    }

    private async Task HandleExportTracesAsync(HttpContext context, bool csv)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var until = scope.ToUtc ?? DateTime.UtcNow;
        var traces = await LoadAllAsync(page => QueryTracesAsync(scope, until, options =>
        {
            ApplyTraceFilters(context, options);
            options.Page = page;
            options.PageSize = ExportPageSize;
        }, context.RequestAborted)).ConfigureAwait(false);

        await _authService.RecordAuditAsync(context, "ExportTraces", csv ? "CSV" : "JSON", $"Exported {traces.Count} trace(s)").ConfigureAwait(false);
        BeginDownload(context, csv, "runtimelens-traces");
        IExportProvider exporter = csv ? new CsvExportProvider() : new JsonExportProvider();
        await exporter.ExportAsync(traces, context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleExportLogsAsync(HttpContext context, bool csv)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var until = scope.ToUtc ?? DateTime.UtcNow;
        var logs = scope.IsEmpty ? [] : await LoadAllAsync(page =>
        {
            var options = CreateLogQuery(context, scope with { ToUtc = until });
            options.Page = page;
            options.PageSize = ExportPageSize;
            return _store.QueryLogsAsync(options, context.RequestAborted).AsTask();
        }).ConfigureAwait(false);

        await _authService.RecordAuditAsync(context, "ExportLogs", csv ? "CSV" : "JSON", $"Exported {logs.Count} log(s)").ConfigureAwait(false);
        BeginDownload(context, csv, "runtimelens-logs");
        if (csv) await new CsvExportProvider().ExportLogsAsync(logs, context.Response.Body, context.RequestAborted).ConfigureAwait(false);
        else await new JsonExportProvider().ExportLogsAsync(logs, context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private static void BeginDownload(HttpContext context, bool csv, string name)
    {
        context.Response.ContentType = csv ? "text/csv; charset=utf-8" : "application/json; charset=utf-8";
        context.Response.Headers["Content-Disposition"] = $"attachment; filename={name}.{(csv ? "csv" : "json")}";
    }

    private async Task HandleClearAllApiAsync(HttpContext context)
    {
        await _store.ClearAsync(context.RequestAborted).ConfigureAwait(false);
        _analysis.ClearAlerts();
        _analytics.Invalidate();
        _publicWidgetCache.Clear();
        await _authService.RecordAuditAsync(context, "TelemetryCleared", "telemetry", "Cleared captured traces, logs, metrics, and alerts").ConfigureAwait(false);
        await WriteJsonAsync(context, new { cleared = true }).ConfigureAwait(false);
    }

    private async Task HandleSettingsApiAsync(HttpContext context)
    {
        await WriteJsonAsync(context, new
        {
            serviceName = _runtimeOptions.ServiceName,
            environment = _runtimeOptions.Environment,
            instanceId = _runtimeOptions.InstanceId,
            version = RuntimeLensActivityContext.Source.Version,
            features = new
            {
                dashboard = _runtimeOptions.EnableDashboard,
                logging = _runtimeOptions.EnableLogging,
                tracing = _runtimeOptions.EnableTracing,
                metrics = _runtimeOptions.EnableMetrics,
                runtimeMetrics = _runtimeOptions.EnableRuntimeMetrics,
                alerting = _runtimeOptions.EnableAlerting,
                httpTracking = _runtimeOptions.EnableHttpTracking,
                sqlTracking = _runtimeOptions.EnableSqlTracking,
                redisTracking = _runtimeOptions.EnableRedisTracking,
                memoryTracking = _runtimeOptions.EnableMemoryTracking,
                gcTracking = _runtimeOptions.EnableGcTracking
            },
            sampling = new { rate = _runtimeOptions.Sampling.Rate },
            pipeline = new
            {
                queueCapacity = _runtimeOptions.Pipeline.QueueCapacity,
                batchSize = _runtimeOptions.Pipeline.BatchSize,
                flushIntervalMs = _runtimeOptions.Pipeline.FlushIntervalMs,
                dropPolicy = _runtimeOptions.Pipeline.DropPolicy.ToString(),
                stats = _engine.GetPipelineStats()
            },
            collector = (_engine as RuntimeLensEngine)?.GetCollectorStatus(),
            storage = await _store.GetStorageStatsAsync(context.RequestAborted).ConfigureAwait(false),
            retention = new
            {
                enforceTimeRetention = _runtimeOptions.Retention.EnforceTimeRetention,
                enforceRowCaps = _runtimeOptions.Retention.EnforceRowCaps,
                tracesDays = _runtimeOptions.Retention.Traces.TotalDays,
                logsDays = _runtimeOptions.Retention.Logs.TotalDays,
                metricsDays = _runtimeOptions.Retention.Metrics.TotalDays,
                alertsDays = _runtimeOptions.Retention.Alerts.TotalDays,
                maxDiskBytes = _runtimeOptions.Retention.MaxDiskBytes,
                diskLowWatermarkRatio = _runtimeOptions.Retention.DiskLowWatermarkRatio
            },
            publicDashboards = new
            {
                enabled = _options.PublicDashboards.Enabled,
                rateLimitPerMinute = _options.PublicDashboards.RateLimitRequestsPerMinute,
                cacheDurationSeconds = _options.PublicDashboards.CacheDurationSeconds,
                maxAllowedTimeRange = _options.PublicDashboards.MaxAllowedTimeRange,
                allowIframeEmbedding = _options.PublicDashboards.AllowIframeEmbedding
            },
            masking = new
            {
                enabled = _runtimeOptions.Masking.Enabled,
                maskSqlParameters = _runtimeOptions.Masking.MaskSqlParameters,
                maskConnectionStrings = _runtimeOptions.Masking.MaskConnectionStrings,
                maskCreditCards = _runtimeOptions.Masking.MaskCreditCards,
                maskEmails = _runtimeOptions.Masking.MaskEmails,
                sensitiveKeysCount = _runtimeOptions.Masking.SensitiveKeys.Count
            },
            security = new
            {
                basicAuthEnabled = _options.Authentication.Enabled,
                userManagementEnabled = _authService.IsUserManagementActive,
                altchaRequired = _authService.IsUserManagementActive && _options.Authentication.RequireAltcha,
                authenticatedUser = context.User?.Identity?.IsAuthenticated == true ? (context.User.Identity.Name ?? "authenticated") : string.Empty,
                authorizationPolicyConfigured = !string.IsNullOrWhiteSpace(_options.Access.AuthorizationPolicy),
                rbacConfigured = _options.Access.ViewerRoles.Count > 0 || _options.Access.OperatorRoles.Count > 0 || _options.Access.AdminRoles.Count > 0,
                csrfProtectionEnabled = _options.Access.RequireCsrfHeader,
                allowAnonymousInProduction = _options.Access.AllowAnonymousInProduction,
                rateLimitPerMinute = _options.Access.RateLimitRequestsPerMinute
            }
        }).ConfigureAwait(false);
    }
}
