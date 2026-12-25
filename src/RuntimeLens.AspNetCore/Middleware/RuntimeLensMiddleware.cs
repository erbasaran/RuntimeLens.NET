using Microsoft.AspNetCore.Diagnostics;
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
/// ASP.NET Core APM middleware for incoming HTTP request profiling, route-template grouping, W3C trace context and
/// correlation header propagation, and exception capture.
/// </summary>
public sealed class RuntimeLensMiddleware
{
    private const string CorrelationHeaderName = "X-Correlation-ID";
    private const string TraceIdHeaderName = "X-RuntimeLens-TraceId";
    private const int MaxCorrelationIdLength = 128;

    /// <summary>Status recorded when the caller disconnected before a response was produced.</summary>
    private const int StatusClientClosedRequest = 499;

    private readonly RequestDelegate _next;
    private readonly IRuntimeLens _engine;
    private readonly RuntimeLensOptions _options;

    public RuntimeLensMiddleware(RequestDelegate next, IRuntimeLens engine, IOptions<RuntimeLensOptions> options)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options?.Value ?? new RuntimeLensOptions();
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (!_options.EnableHttpTracking || !_options.EnableTracing) return _next(context);

        var path = context.Request.Path.Value ?? string.Empty;
        return IsExcluded(path) ? InvokeSuppressedAsync(context) : InvokeTrackedAsync(context, path);
    }

    private bool IsExcluded(string path)
    {
        var filters = _options.Filters;
        if (!filters.TrackDashboardRequests && !string.IsNullOrEmpty(filters.DashboardRoutePrefix) && RuntimeHelper.MatchesPathPrefix(path, filters.DashboardRoutePrefix))
        {
            return true;
        }

        if (NoiseFilter.IsNoisePath(path) || filters.IsIngestionPath(path)) return true;
        foreach (var ignored in filters.IgnoredPaths)
        {
            if (RuntimeHelper.MatchesPathPrefix(path, ignored)) return true;
        }
        return false;
    }

    /// <summary>
    /// Runs an excluded request without recording it or anything it does, so that health checks do not leave orphaned
    /// database spans behind.
    /// </summary>
    private async Task InvokeSuppressedAsync(HttpContext context)
    {
        using (RuntimeLensActivityContext.SuppressInstrumentation())
        {
            await _next(context).ConfigureAwait(false);
        }
    }

    private async Task InvokeTrackedAsync(HttpContext context, string path)
    {
        var request = context.Request;
        var method = request.Method;
        var operationName = $"{method} {path}";
        using var scope = _engine is RuntimeLensEngine engine
            ? engine.StartServerScope(operationName, TelemetryCategories.Http, request.Headers["traceparent"], request.Headers["tracestate"])
            : _engine.StartScope(operationName, TelemetryCategories.Http);

        var correlationId = ResolveCorrelationId(request, scope.TraceId);
        context.Response.Headers[CorrelationHeaderName] = correlationId;
        if (!string.IsNullOrEmpty(scope.TraceId))
        {
            context.Response.Headers[TraceIdHeaderName] = scope.TraceId;
        }

        // Streaming connections stay open for as long as the client is interested. Their latency is the time to the first byte.
        var stream = IsStreaming(context) ? new StreamTiming(context) : null;
        var startTimestamp = RuntimeHelper.GetTimestamp();
        Exception? exception = null;

        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            exception = ex;
            throw;
        }
        finally
        {
            var elapsedMs = stream?.GetElapsedMilliseconds(startTimestamp) ?? RuntimeHelper.GetElapsedMilliseconds(startTimestamp);
            Complete(context, scope, method, path, correlationId, elapsedMs, stream != null, exception);
        }
    }

    private void Complete(HttpContext context, ISpanScope scope, string method, string path, string correlationId, double elapsedMs, bool isStream, Exception? exception)
    {
        var statusCode = context.Response.StatusCode;
        if (exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
        {
            // The caller gave up. That is neither a server error nor an exception worth investigating.
            statusCode = StatusClientClosedRequest;
            exception = null;
        }
        else if (exception != null && !context.Response.HasStarted && statusCode < 400)
        {
            statusCode = exception is BadHttpRequestException badRequest ? badRequest.StatusCode : StatusCodes.Status500InternalServerError;
        }

        else if (exception is null && statusCode >= 500)
        {
            // An exception handler further down the pipeline already produced the error response.
            exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        }

        var routeTemplate = ResolveRouteTemplate(context, path, statusCode);

        if (scope is RuntimeLensScope span)
        {
            if (exception != null) span.TrackException(exception);
            span.AddTag("correlation.id", correlationId);
            if (isStream)
            {
                span.AddTag("http.streaming", "true");
                span.SetExplicitDuration(elapsedMs);
            }
            span.SetEndpoint($"{method} {routeTemplate}");
            span.SetHttpStatusCode(statusCode);
            span.SetHttpDetails(new HttpDiagnosticInfo
            {
                Method = method,
                Url = path + context.Request.QueryString.Value,
                RouteTemplate = routeTemplate,
                Host = context.Request.Host.Value ?? string.Empty,
                StatusCode = statusCode,
                DurationMs = elapsedMs,
                ClientIp = context.Connection.RemoteIpAddress?.ToString() ?? string.Empty,
                UserAgent = RuntimeHelper.Truncate(context.Request.Headers.UserAgent.ToString(), 256),
                IsOutgoing = false,
                ErrorMessage = exception?.Message ?? string.Empty
            });
        }
        else if (exception != null)
        {
            scope.TrackException(exception);
        }

        if (_options.EnableMetrics)
        {
            var statusClass = statusCode switch { >= 500 => "5xx", >= 400 => "4xx", >= 300 => "3xx", >= 200 => "2xx", _ => "1xx" };
            _engine.Metrics.Counter("http.server.requests", "count").Increment(
                1.0,
                new KeyValuePair<string, string>("method", method),
                new KeyValuePair<string, string>("status_class", statusClass));
            _engine.Metrics.Histogram("http.server.duration", "ms").Record(
                Math.Round(elapsedMs, 2),
                new KeyValuePair<string, string>("route", routeTemplate));
        }
    }

    /// <summary>
    /// Accepts the caller's correlation id when it is safe to echo in a header and to write to logs.
    /// </summary>
    private static string ResolveCorrelationId(HttpRequest request, string traceId)
    {
        var provided = request.Headers[CorrelationHeaderName].ToString();
        if (provided.Length is > 0 and <= MaxCorrelationIdLength && provided.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/' or '|'))
        {
            return provided;
        }

        return string.IsNullOrEmpty(traceId) ? Guid.NewGuid().ToString("N") : traceId;
    }

    private static bool IsStreaming(HttpContext context)
        => context.WebSockets.IsWebSocketRequest || context.Request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);

    private static string ResolveRouteTemplate(HttpContext context, string path, int statusCode)
    {
        if (context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { Length: > 0 } raw })
        {
            return raw.StartsWith('/') ? raw : "/" + raw;
        }

        // Scanners request arbitrary paths. Group them so that they cannot flood the endpoint list.
        return statusCode == StatusCodes.Status404NotFound ? "(not found)" : PathNormalizer.Normalize(path);
    }

    private sealed class StreamTiming
    {
        private long _firstByteTimestamp;

        public StreamTiming(HttpContext context) => context.Response.OnStarting(static state =>
        {
            Volatile.Write(ref ((StreamTiming)state)._firstByteTimestamp, RuntimeHelper.GetTimestamp());
            return Task.CompletedTask;
        }, this);

        public double GetElapsedMilliseconds(long startTimestamp)
        {
            var firstByte = Volatile.Read(ref _firstByteTimestamp);
            return firstByte == 0
                ? RuntimeHelper.GetElapsedMilliseconds(startTimestamp)
                : (firstByte - startTimestamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }
    }
}
