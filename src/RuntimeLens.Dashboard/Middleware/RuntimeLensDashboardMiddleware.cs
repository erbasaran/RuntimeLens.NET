using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Analysis;
using RuntimeLens.Dashboard.Localization;
using RuntimeLens.Dashboard.Options;
using RuntimeLens.Exporters;

namespace RuntimeLens.Dashboard.Middleware;

/// <summary>
/// ASP.NET Core middleware for serving the RuntimeLens Dashboard web UI and REST API.
/// </summary>
public sealed class RuntimeLensDashboardMiddleware
{
    private readonly RequestDelegate _next;
    private readonly DashboardOptions _options;
    private readonly IRuntimeLens _engine;
    private readonly string _localizedDashboardHtml;
    private readonly DateTime _startedAtUtc = DateTime.UtcNow;

    public RuntimeLensDashboardMiddleware(RequestDelegate next, IOptions<DashboardOptions> options, IRuntimeLens engine)
    {
        _next = next;
        _options = options.Value;
        _engine = engine;

        // Load embedded dashboard HTML asset
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = "RuntimeLens.Dashboard.Assets.dashboard.html";

        string rawHtml;
        using (var stream = assembly.GetManifestResourceStream(resourceName))
        {
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                rawHtml = reader.ReadToEnd();
            }
            else
            {
                rawHtml = "<html><body><h1>Dashboard asset missing.</h1></body></html>";
            }
        }

        var slowThresholdMs = _engine is RuntimeLensEngine coreEngine
            ? coreEngine.Options.Filters.SlowRequestThresholdMs
            : 500.0;

        // Pre-render server-side localized HTML template based on Program.cs configured options
        _localizedDashboardHtml = InjectConfiguration(rawHtml, _options, slowThresholdMs);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var routePrefix = _options.RoutePrefix.TrimEnd('/');

        if (!path.StartsWith(routePrefix, StringComparison.OrdinalIgnoreCase))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Prevent accidental matching of sibling paths like "/runtimelens-other"
        var relativePath = path.Substring(routePrefix.Length);
        if (relativePath.Length > 0 && relativePath[0] != '/')
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Serve REST APIs
        if (relativePath.Equals("/api/overview", StringComparison.OrdinalIgnoreCase))
        {
            await HandleOverviewApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/traces", StringComparison.OrdinalIgnoreCase))
        {
            await HandleTracesApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.StartsWith("/api/traces/", StringComparison.OrdinalIgnoreCase))
        {
            var id = Uri.UnescapeDataString(relativePath.Substring("/api/traces/".Length).Trim('/'));
            await HandleTraceByIdApiAsync(context, id).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/alerts", StringComparison.OrdinalIgnoreCase))
        {
            await HandleAlertsApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/alerts/clear", StringComparison.OrdinalIgnoreCase) &&
            HttpMethods.IsPost(context.Request.Method))
        {
            await HandleClearAlertsApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/compare", StringComparison.OrdinalIgnoreCase))
        {
            await HandleCompareApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/clear", StringComparison.OrdinalIgnoreCase) &&
            HttpMethods.IsPost(context.Request.Method))
        {
            await HandleClearAllApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.StartsWith("/api/export/json", StringComparison.OrdinalIgnoreCase))
        {
            await HandleExportJsonAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.StartsWith("/api/export/csv", StringComparison.OrdinalIgnoreCase))
        {
            await HandleExportCsvAsync(context).ConfigureAwait(false);
            return;
        }

        // Serve Pre-localized UI Dashboard HTML with defensive headers
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(_localizedDashboardHtml, context.RequestAborted).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleOverviewApiAsync(HttpContext context)
    {
        if (_engine is not RuntimeLensEngine coreEngine)
        {
            await context.Response.WriteAsJsonAsync(new { totalTraces = 0, avgLatencyMs = 0.0, activeAlerts = 0, memoryAllocatedBytes = 0L }, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var traces = await coreEngine.Storage.GetTracesAsync(1000, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        var activeAlerts = coreEngine.Analysis.GetActiveAlerts();
        var slowThresholdMs = coreEngine.Options.Filters.SlowRequestThresholdMs;

        // Calculate overview stats using root trace spans (ParentSpanId is empty) to avoid double counting nested child memory
        var rootTraces = traces.Where(t => string.IsNullOrEmpty(t.ParentSpanId)).ToList();
        if (rootTraces.Count == 0 && traces.Count > 0)
        {
            rootTraces = traces.ToList();
        }

        var total = rootTraces.Count;
        var sortedDurations = rootTraces.Select(t => t.DurationMs).OrderBy(d => d).ToArray();
        var avgLatency = total > 0 ? sortedDurations.Average() : 0.0;
        var p50Latency = ComputePercentile(sortedDurations, 50);
        var p95Latency = ComputePercentile(sortedDurations, 95);
        var p99Latency = ComputePercentile(sortedDurations, 99);
        var maxLatency = total > 0 ? sortedDurations[^1] : 0.0;
        var totalMem = rootTraces.Sum(t => t.MemoryAllocatedBytes);
        var errorCount = rootTraces.Count(t => t.Exception != null);
        var errorRatePercent = total > 0 ? Math.Round((double)errorCount / total * 100.0, 2) : 0.0;
        var slowCount = rootTraces.Count(t => t.DurationMs >= slowThresholdMs);

        var categoryBreakdown = traces
            .GroupBy(t => string.IsNullOrWhiteSpace(t.Category) ? "General" : t.Category, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                category = g.First().Category,
                count = g.Count(),
                avgLatencyMs = Math.Round(g.Average(x => x.DurationMs), 2),
                errorCount = g.Count(x => x.Exception != null)
            })
            .OrderByDescending(c => c.count)
            .ToList();

        var topSlowOperations = rootTraces
            .GroupBy(t => t.OperationName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                operationName = g.First().OperationName,
                category = g.First().Category,
                count = g.Count(),
                avgLatencyMs = Math.Round(g.Average(x => x.DurationMs), 2),
                maxLatencyMs = Math.Round(g.Max(x => x.DurationMs), 2),
                errorCount = g.Count(x => x.Exception != null),
                avgMemoryBytes = (long)g.Average(x => x.MemoryAllocatedBytes)
            })
            .OrderByDescending(op => op.avgLatencyMs)
            .Take(5)
            .ToList();

        var recentTimeline = rootTraces
            .OrderByDescending(t => t.StartTimestampUtc)
            .Take(32)
            .Reverse()
            .Select(t => new
            {
                traceId = t.TraceId,
                spanId = t.SpanId,
                operationName = t.OperationName,
                category = t.Category,
                startTimestampUtc = t.StartTimestampUtc,
                durationMs = Math.Round(t.DurationMs, 2),
                memoryAllocatedBytes = t.MemoryAllocatedBytes,
                hasError = t.Exception != null,
                isSlow = t.DurationMs >= slowThresholdMs
            })
            .ToList();

        var runtime = new
        {
            gcHeapBytes = GC.GetTotalMemory(false),
            workingSetBytes = Environment.WorkingSet,
            gen0Collections = GC.CollectionCount(0),
            gen1Collections = GC.CollectionCount(1),
            gen2Collections = GC.CollectionCount(2),
            threadCount = ThreadPool.ThreadCount,
            pendingWorkItems = ThreadPool.PendingWorkItemCount,
            uptimeSeconds = Math.Max(0, (long)(DateTime.UtcNow - _startedAtUtc).TotalSeconds),
            frameworkDescription = RuntimeInformation.FrameworkDescription,
            osDescription = RuntimeInformation.OSDescription,
            processorCount = Environment.ProcessorCount,
            storageMode = coreEngine.Options.Storage.Mode.ToString(),
            samplingRate = coreEngine.Options.Sampling.Rate
        };

        var overview = new
        {
            totalTraces = total,
            avgLatencyMs = avgLatency,
            p50LatencyMs = p50Latency,
            p95LatencyMs = p95Latency,
            p99LatencyMs = p99Latency,
            maxLatencyMs = maxLatency,
            activeAlerts = activeAlerts.Count,
            memoryAllocatedBytes = totalMem,
            errorCount,
            errorRatePercent,
            slowCount,
            slowThresholdMs,
            categoryBreakdown,
            topSlowOperations,
            recentTimeline,
            runtime
        };

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(overview, context.RequestAborted).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleTracesApiAsync(HttpContext context)
    {
        if (_engine is not RuntimeLensEngine coreEngine)
        {
            await context.Response.WriteAsJsonAsync(new PagedQueryResult<object>(), context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var query = context.Request.Query["query"].ToString();
        var category = context.Request.Query["category"].ToString();
        var page = int.TryParse(context.Request.Query["page"], out var p) ? p : 1;
        var pageSize = int.TryParse(context.Request.Query["pageSize"], out var ps) ? ps : 25;
        var onlySlow = bool.TryParse(context.Request.Query["onlySlow"], out var s) && s;
        var onlyErrors = bool.TryParse(context.Request.Query["onlyErrors"], out var e) && e;
        var sortBy = context.Request.Query["sortBy"].ToString();
        var sortDesc = !bool.TryParse(context.Request.Query["sortDesc"], out var sd) || sd;

        var queryOptions = new TraceQueryOptions
        {
            Query = query,
            Category = category,
            Page = page,
            PageSize = pageSize,
            OnlySlow = onlySlow,
            OnlyErrors = onlyErrors,
            SlowThresholdMs = coreEngine.Options.Filters.SlowRequestThresholdMs,
            SortBy = string.IsNullOrWhiteSpace(sortBy) ? "Date" : sortBy,
            SortDescending = sortDesc
        };

        var pagedResult = await coreEngine.Storage.QueryTracesAsync(queryOptions, context.RequestAborted).ConfigureAwait(false);

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(pagedResult, context.RequestAborted).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleTraceByIdApiAsync(HttpContext context, string id)
    {
        if (_engine is not RuntimeLensEngine coreEngine || string.IsNullOrWhiteSpace(id))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var snapshot = await coreEngine.Storage.GetTraceByIdAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (snapshot is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(snapshot, context.RequestAborted).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleAlertsApiAsync(HttpContext context)
    {
        if (_engine is not RuntimeLensEngine coreEngine)
        {
            await context.Response.WriteAsJsonAsync(Array.Empty<object>(), context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var activeAlerts = coreEngine.Analysis.GetActiveAlerts();
        var alertDtos = activeAlerts.Select(a => new
        {
            id = a.Id,
            ruleName = a.RuleName,
            message = a.Message,
            severity = a.Severity.ToString(),
            traceId = a.TraceId,
            timestampUtc = a.TimestampUtc
        });

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(alertDtos, context.RequestAborted).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleClearAlertsApiAsync(HttpContext context)
    {
        if (_engine is RuntimeLensEngine coreEngine)
        {
            coreEngine.Analysis.ClearAlerts();
        }

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new { cleared = true }, context.RequestAborted).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleClearAllApiAsync(HttpContext context)
    {
        if (_engine is RuntimeLensEngine coreEngine)
        {
            await coreEngine.Storage.ClearAsync(context.RequestAborted).ConfigureAwait(false);
            coreEngine.Analysis.ClearAlerts();
        }

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new { cleared = true }, context.RequestAborted).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleCompareApiAsync(HttpContext context)
    {
        if (_engine is not RuntimeLensEngine coreEngine)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var baseId = context.Request.Query["baseId"].ToString();
        var targetId = context.Request.Query["targetId"].ToString();

        if (string.IsNullOrWhiteSpace(baseId) || string.IsNullOrWhiteSpace(targetId))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "Both baseId and targetId are required." }, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var baseSnapshot = await coreEngine.Storage.GetTraceByIdAsync(baseId, context.RequestAborted).ConfigureAwait(false);
        var targetSnapshot = await coreEngine.Storage.GetTraceByIdAsync(targetId, context.RequestAborted).ConfigureAwait(false);

        if (baseSnapshot is null || targetSnapshot is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { error = "One or both trace snapshots could not be found." }, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var comparison = SnapshotComparer.Compare(baseSnapshot, targetSnapshot);
        var payload = new
        {
            comparison,
            baseTrace = new
            {
                traceId = baseSnapshot.TraceId,
                spanId = baseSnapshot.SpanId,
                operationName = baseSnapshot.OperationName,
                category = baseSnapshot.Category,
                durationMs = baseSnapshot.DurationMs,
                memoryAllocatedBytes = baseSnapshot.MemoryAllocatedBytes,
                gen0Collections = baseSnapshot.Gen0Collections,
                gen1Collections = baseSnapshot.Gen1Collections,
                gen2Collections = baseSnapshot.Gen2Collections,
                hasError = baseSnapshot.Exception != null,
                startTimestampUtc = baseSnapshot.StartTimestampUtc
            },
            targetTrace = new
            {
                traceId = targetSnapshot.TraceId,
                spanId = targetSnapshot.SpanId,
                operationName = targetSnapshot.OperationName,
                category = targetSnapshot.Category,
                durationMs = targetSnapshot.DurationMs,
                memoryAllocatedBytes = targetSnapshot.MemoryAllocatedBytes,
                gen0Collections = targetSnapshot.Gen0Collections,
                gen1Collections = targetSnapshot.Gen1Collections,
                gen2Collections = targetSnapshot.Gen2Collections,
                hasError = targetSnapshot.Exception != null,
                startTimestampUtc = targetSnapshot.StartTimestampUtc
            }
        };

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(payload, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleExportJsonAsync(HttpContext context)
    {
        if (_engine is not RuntimeLensEngine coreEngine) return;
        var traces = await coreEngine.Storage.GetTracesAsync(1000, cancellationToken: context.RequestAborted).ConfigureAwait(false);

        context.Response.ContentType = "application/json";
        context.Response.Headers["Content-Disposition"] = "attachment; filename=runtimelens-traces.json";

        var exporter = new JsonExportProvider();
        await exporter.ExportAsync(traces, context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleExportCsvAsync(HttpContext context)
    {
        if (_engine is not RuntimeLensEngine coreEngine) return;
        var traces = await coreEngine.Storage.GetTracesAsync(1000, cancellationToken: context.RequestAborted).ConfigureAwait(false);

        context.Response.ContentType = "text/csv";
        context.Response.Headers["Content-Disposition"] = "attachment; filename=runtimelens-traces.csv";

        var exporter = new CsvExportProvider();
        await exporter.ExportAsync(traces, context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private static double ComputePercentile(double[] sortedValues, double percentile)
    {
        if (sortedValues.Length == 0) return 0.0;
        if (sortedValues.Length == 1) return Math.Round(sortedValues[0], 2);

        var rank = (percentile / 100.0) * (sortedValues.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        if (lower == upper) return Math.Round(sortedValues[lower], 2);

        var interpolated = sortedValues[lower] + (rank - lower) * (sortedValues[upper] - sortedValues[lower]);
        return Math.Round(interpolated, 2);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Static localization dictionary JSON serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "Static localization dictionary JSON serialization.")]
    private static string InjectConfiguration(string html, DashboardOptions options, double slowThresholdMs)
    {
        var defaultLang = string.Equals(options.DefaultLanguage, "tr", StringComparison.OrdinalIgnoreCase) ? "tr" : "en";
        var dictionary = DashboardLocalization.GetAll(defaultLang);
        foreach (var kv in dictionary)
        {
            html = html.Replace($"{{{{LOC_{kv.Key}}}}}", kv.Value);
        }

        var allLocales = new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = DashboardLocalization.GetAll("en"),
            ["tr"] = DashboardLocalization.GetAll("tr")
        };

        var i18nJson = JsonSerializer.Serialize(allLocales).Replace("</", "<\\/");
        var theme = string.Equals(options.DefaultTheme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        var routePrefix = (options.RoutePrefix ?? "/runtimelens").TrimEnd('/');

        html = html.Replace("{{DEFAULT_LANGUAGE}}", defaultLang);
        html = html.Replace("{{DEFAULT_THEME}}", theme);
        html = html.Replace("{{USE_UTC_TIMESTAMP}}", options.UseUtcTimestamp.ToString().ToLowerInvariant());
        html = html.Replace("{{ROUTE_PREFIX}}", routePrefix);
        html = html.Replace("{{SLOW_THRESHOLD_MS}}", slowThresholdMs.ToString(CultureInfo.InvariantCulture));
        html = html.Replace("{{I18N_JSON}}", i18nJson);

        return html;
    }
}
