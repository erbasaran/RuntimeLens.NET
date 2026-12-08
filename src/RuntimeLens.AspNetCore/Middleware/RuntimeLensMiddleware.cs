using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens.AspNetCore.Middleware;

/// <summary>
/// ASP.NET Core APM middleware for incoming HTTP request profiling, route-template grouping,
/// correlation header propagation, exception capture, and sensitive data masking.
/// </summary>
public sealed class RuntimeLensMiddleware
{
    private const string CorrelationHeaderName = "X-Correlation-ID";
    private const string TraceIdHeaderName = "X-RuntimeLens-TraceId";

    private readonly RequestDelegate _next;
    private readonly IRuntimeLens _engine;
    private readonly RuntimeLensOptions _options;

    public RuntimeLensMiddleware(RequestDelegate next, IRuntimeLens engine, IOptions<RuntimeLensOptions> options)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options?.Value ?? new RuntimeLensOptions();
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!_options.EnableHttpTracking || !_options.EnableTracing)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var filters = _options.Filters;

        // 1. Exclude RuntimeLens internal dashboard requests (and suppress self-logging noise)
        if (!filters.TrackDashboardRequests &&
            !string.IsNullOrEmpty(filters.DashboardRoutePrefix) &&
            RuntimeHelper.MatchesPathPrefix(path, filters.DashboardRoutePrefix))
        {
            using (RuntimeLensActivityContext.SuppressLogging())
            {
                await _next(context).ConfigureAwait(false);
            }
            return;
        }

        // 2. Skip DevTools noise, favicons, hot reload, and explicitly ignored paths
        if (NoiseFilter.IsNoisePath(path) || MatchesIgnoredPath(path, filters.IgnoredPaths))
        {
            using (RuntimeLensActivityContext.SuppressLogging())
            {
                await _next(context).ConfigureAwait(false);
            }
            return;
        }

        // 3. Get or generate correlation ID
        if (!context.Request.Headers.TryGetValue(CorrelationHeaderName, out var correlationId) || string.IsNullOrWhiteSpace(correlationId))
        {
            correlationId = Guid.NewGuid().ToString("N");
        }

        var method = context.Request.Method;
        var initialOperationName = $"{method} {path}";
        using var scope = _engine.StartScope(initialOperationName, category: "HTTP");

        // Propagate correlation headers before response body starts
        context.Response.Headers[CorrelationHeaderName] = correlationId;
        if (!string.IsNullOrEmpty(scope.TraceId))
        {
            context.Response.Headers[TraceIdHeaderName] = scope.TraceId;
        }

        var rawUrl = path + (context.Request.QueryString.HasValue ? context.Request.QueryString.Value : string.Empty);
        var coreEngine = _engine as RuntimeLensEngine;
        var safeUrl = coreEngine != null ? coreEngine.Masker.MaskUrl(rawUrl) : rawUrl;
        var clientIp = context.Connection.RemoteIpAddress?.ToString() ?? string.Empty;
        var userAgent = RuntimeHelper.Truncate(context.Request.Headers["User-Agent"].ToString(), 256);

        scope.AddTag("http.method", method);
        scope.AddTag("http.path", path);
        scope.AddTag("correlation.id", correlationId.ToString());
        if (!string.IsNullOrEmpty(context.Request.Host.Value))
        {
            scope.AddTag("http.host", context.Request.Host.Value);
        }

        var startTimestamp = RuntimeHelper.GetTimestamp();
        Exception? capturedException = null;

        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            capturedException = ex;
            scope.TrackException(ex);
            throw;
        }
        finally
        {
            var elapsedMs = RuntimeHelper.GetElapsedMilliseconds(startTimestamp);
            var statusCode = capturedException != null && context.Response.StatusCode < 400
                ? StatusCodes.Status500InternalServerError
                : context.Response.StatusCode;

            var routeTemplate = ResolveRouteTemplate(context, path);
            var endpointName = $"{method} {routeTemplate}";

            scope.AddTag("http.route", routeTemplate);
            scope.AddTag("http.status_code", statusCode.ToString());
            scope.RecordMetric("http.request.duration", Math.Round(elapsedMs, 2), "ms");

            if (scope is RuntimeLensScope rlScope)
            {
                rlScope.SetEndpoint(endpointName);
                rlScope.SetHttpStatusCode(statusCode);
                rlScope.SetHttpDetails(new HttpDiagnosticInfo
                {
                    Method = method,
                    Url = safeUrl,
                    RouteTemplate = routeTemplate,
                    Host = context.Request.Host.Value ?? string.Empty,
                    StatusCode = statusCode,
                    DurationMs = elapsedMs,
                    ClientIp = clientIp,
                    UserAgent = userAgent,
                    IsOutgoing = false,
                    ErrorMessage = capturedException?.Message ?? string.Empty
                });
            }

            if (_options.EnableMetrics)
            {
                var statusClass = statusCode >= 500 ? "5xx" : statusCode >= 400 ? "4xx" : statusCode >= 300 ? "3xx" : "2xx";
                _engine.Metrics.Counter("http.server.requests", "count").Increment(
                    1.0,
                    new KeyValuePair<string, string>("method", method),
                    new KeyValuePair<string, string>("status_class", statusClass));
                _engine.Metrics.Histogram("http.server.duration", "ms").Record(
                    Math.Round(elapsedMs, 2),
                    new KeyValuePair<string, string>("route", routeTemplate));
            }
        }
    }

    private static string ResolveRouteTemplate(HttpContext context, string fallbackPath)
    {
        if (context.GetEndpoint() is RouteEndpoint routeEndpoint &&
            !string.IsNullOrWhiteSpace(routeEndpoint.RoutePattern.RawText))
        {
            var raw = routeEndpoint.RoutePattern.RawText!;
            return raw.StartsWith('/') ? raw : "/" + raw;
        }

        // Normalize numeric/GUID path segments when no ASP.NET Core route template is attached
        return NormalizeFallbackPath(fallbackPath);
    }

    private static string NormalizeFallbackPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path == "/") return "/";

        var segments = path.Split('/');
        var changed = false;

        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (string.IsNullOrEmpty(seg)) continue;

            if (long.TryParse(seg, out _))
            {
                segments[i] = "{id}";
                changed = true;
            }
            else if (Guid.TryParse(seg, out _))
            {
                segments[i] = "{guid}";
                changed = true;
            }
        }

        return changed ? string.Join("/", segments) : path;
    }

    private static bool MatchesIgnoredPath(string path, IReadOnlyCollection<string> ignoredPaths)
    {
        if (ignoredPaths.Count == 0) return false;
        foreach (var p in ignoredPaths)
        {
            if (RuntimeHelper.MatchesPathPrefix(path, p))
                return true;
        }
        return false;
    }
}
