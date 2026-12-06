using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Utils;

namespace RuntimeLens.AspNetCore.Middleware;

/// <summary>
/// ASP.NET Core middleware for HTTP request profiling, status tracking, and correlation ID propagation.
/// </summary>
public sealed class RuntimeLensMiddleware
{
    private const string CorrelationHeaderName = "X-Correlation-ID";
    private const string TraceIdHeaderName = "X-RuntimeLens-TraceId";

    private readonly RequestDelegate _next;
    private readonly IRuntimeLens _engine;
    private readonly FilterOptions _filterOptions;

    public RuntimeLensMiddleware(RequestDelegate next, IRuntimeLens engine, IOptions<RuntimeLensOptions> options)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _filterOptions = options?.Value.Filters ?? new FilterOptions();
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;

        // 1. Exclude RuntimeLens internal dashboard requests unless TrackDashboardRequests is explicitly enabled
        if (!_filterOptions.TrackDashboardRequests &&
            !string.IsNullOrEmpty(_filterOptions.DashboardRoutePrefix) &&
            path.StartsWith(_filterOptions.DashboardRoutePrefix, StringComparison.OrdinalIgnoreCase))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // 2. Skip DevTools noise (com.chrome.devtools, .well-known), favicons, hot reload, and explicitly ignored paths
        if (NoiseFilter.IsNoisePath(path) ||
            _filterOptions.IgnoredPaths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Get or generate correlation ID
        if (!context.Request.Headers.TryGetValue(CorrelationHeaderName, out var correlationId) || string.IsNullOrWhiteSpace(correlationId))
        {
            correlationId = Guid.NewGuid().ToString("N");
        }

        var operationName = $"{context.Request.Method} {path}";
        using var scope = _engine.StartScope(operationName, category: "HTTP");

        // Propagate headers
        context.Response.Headers[CorrelationHeaderName] = correlationId;
        context.Response.Headers[TraceIdHeaderName] = scope.TraceId;

        scope.AddTag("http.method", context.Request.Method);
        scope.AddTag("http.path", path);
        scope.AddTag("correlation.id", correlationId!);

        var startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            await _next(context).ConfigureAwait(false);

            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            scope.AddTag("http.status_code", context.Response.StatusCode.ToString());
            scope.RecordMetric("http.request.duration", Math.Round(elapsedMs, 2), "ms");
        }
        catch (Exception ex)
        {
            scope.TrackException(ex);
            throw;
        }
    }
}
