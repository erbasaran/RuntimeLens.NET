using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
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

        // Pre-render server-side localized HTML template based on Program.cs configured options
        _localizedDashboardHtml = InjectLocalization(rawHtml, _options);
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

        var relativePath = path.Substring(routePrefix.Length);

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

        if (relativePath.Equals("/api/alerts", StringComparison.OrdinalIgnoreCase))
        {
            await HandleAlertsApiAsync(context).ConfigureAwait(false);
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

        // Serve Pre-localized UI Dashboard HTML
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(_localizedDashboardHtml).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleOverviewApiAsync(HttpContext context)
    {
        if (_engine is not RuntimeLensEngine coreEngine)
        {
            await context.Response.WriteAsJsonAsync(new { totalTraces = 0 }).ConfigureAwait(false);
            return;
        }

        var traces = await coreEngine.Storage.GetTracesAsync(1000).ConfigureAwait(false);
        var activeAlerts = coreEngine.Analysis.GetActiveAlerts();

        // Calculate overview stats using root trace spans (ParentSpanId is empty) to avoid double counting nested child memory
        var rootTraces = traces.Where(t => string.IsNullOrEmpty(t.ParentSpanId)).ToList();
        if (rootTraces.Count == 0 && traces.Count > 0)
        {
            rootTraces = traces.ToList();
        }

        var total = rootTraces.Count;
        var avgLatency = total > 0 ? rootTraces.Average(t => t.DurationMs) : 0;
        var totalMem = rootTraces.Sum(t => t.MemoryAllocatedBytes);

        var overview = new
        {
            totalTraces = total,
            avgLatencyMs = avgLatency,
            activeAlerts = activeAlerts.Count,
            memoryAllocatedBytes = totalMem
        };

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(overview).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleTracesApiAsync(HttpContext context)
    {
        if (_engine is not RuntimeLensEngine coreEngine)
        {
            await context.Response.WriteAsJsonAsync(new PagedQueryResult<object>()).ConfigureAwait(false);
            return;
        }

        var query = context.Request.Query["query"].ToString();
        var page = int.TryParse(context.Request.Query["page"], out var p) ? p : 1;
        var pageSize = int.TryParse(context.Request.Query["pageSize"], out var ps) ? ps : 25;
        var onlySlow = bool.TryParse(context.Request.Query["onlySlow"], out var s) && s;
        var sortBy = context.Request.Query["sortBy"].ToString();

        var queryOptions = new TraceQueryOptions
        {
            Query = query,
            Page = page,
            PageSize = pageSize,
            OnlySlow = onlySlow,
            SortBy = string.IsNullOrWhiteSpace(sortBy) ? "Date" : sortBy
        };

        var pagedResult = await coreEngine.Storage.QueryTracesAsync(queryOptions).ConfigureAwait(false);

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(pagedResult).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleAlertsApiAsync(HttpContext context)
    {
        if (_engine is not RuntimeLensEngine coreEngine)
        {
            await context.Response.WriteAsJsonAsync(Array.Empty<object>()).ConfigureAwait(false);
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
        await context.Response.WriteAsJsonAsync(alertDtos).ConfigureAwait(false);
    }

    private async Task HandleExportJsonAsync(HttpContext context)
    {
        if (_engine is not RuntimeLensEngine coreEngine) return;
        var traces = await coreEngine.Storage.GetTracesAsync(1000).ConfigureAwait(false);

        context.Response.ContentType = "application/json";
        context.Response.Headers["Content-Disposition"] = "attachment; filename=runtimelens-traces.json";

        var exporter = new JsonExportProvider();
        await exporter.ExportAsync(traces, context.Response.Body).ConfigureAwait(false);
    }

    private async Task HandleExportCsvAsync(HttpContext context)
    {
        if (_engine is not RuntimeLensEngine coreEngine) return;
        var traces = await coreEngine.Storage.GetTracesAsync(1000).ConfigureAwait(false);

        context.Response.ContentType = "text/csv";
        context.Response.Headers["Content-Disposition"] = "attachment; filename=runtimelens-traces.csv";

        var exporter = new CsvExportProvider();
        await exporter.ExportAsync(traces, context.Response.Body).ConfigureAwait(false);
    }

    private static string InjectLocalization(string html, DashboardOptions options)
    {
        var dictionary = DashboardLocalization.GetAll(options.DefaultLanguage ?? "en");
        foreach (var kv in dictionary)
        {
            html = html.Replace($"{{{{LOC_{kv.Key}}}}}", kv.Value);
        }

        var theme = string.Equals(options.DefaultTheme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        var routePrefix = (options.RoutePrefix ?? "/runtimelens").TrimEnd('/');

        html = html.Replace("{{DEFAULT_THEME}}", theme);
        html = html.Replace("{{USE_UTC_TIMESTAMP}}", options.UseUtcTimestamp.ToString().ToLowerInvariant());
        html = html.Replace("{{ROUTE_PREFIX}}", routePrefix);

        return html;
    }
}
