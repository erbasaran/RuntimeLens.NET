using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Dashboard.Analytics;
using RuntimeLens.Dashboard.Localization;
using RuntimeLens.Dashboard.Options;
using RuntimeLens.Dashboard.Security;
using RuntimeLens.Dashboard.Services;
using RuntimeLens.Exporters;
using RuntimeLens.Metrics;
using RuntimeLens.Options;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens.Dashboard.Middleware;

/// <summary>
/// ASP.NET Core middleware serving the embedded zero-CDN RuntimeLens Dashboard SPA,
/// static assets, and bounded REST/SSE observability APIs strictly through storage/engine abstractions.
/// </summary>
public sealed partial class RuntimeLensDashboardMiddleware
{
    private const string CsrfHeaderName = "X-RuntimeLens-CSRF";

    private static readonly JsonSerializerOptions ApiJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = RuntimeLensJsonContext.MaxDepth,
        Converters =
        {
            new FiniteDoubleJsonConverter(),
            new JsonStringEnumConverter<WidgetType>(),
            new JsonStringEnumConverter<WidgetDataSource>(),
            new JsonStringEnumConverter<LogSeverity>(),
            new JsonStringEnumConverter<AlertSeverity>(),
            new JsonStringEnumConverter<AlertState>(),
            new JsonStringEnumConverter<AlertConditionType>(),
            new JsonStringEnumConverter<AlertOperator>(),
            new JsonStringEnumConverter<MetricType>(),
            new JsonStringEnumConverter<TelemetrySpanKind>(),
            new JsonStringEnumConverter<DashboardUserRole>(),
            new JsonStringEnumConverter<NotificationChannelType>()
        }
    };

    private static readonly Regex PublicTokenPattern = new(@"^pub_[A-Za-z0-9_-]{16,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex UsernamePattern = new(@"^[A-Za-z0-9._-]{3,40}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly RequestDelegate _next;
    private readonly DashboardOptions _options;
    private readonly RuntimeLensOptions _runtimeOptions;
    private readonly IRuntimeLens _engine;
    private readonly IRuntimeLensStore _store;
    private readonly IRuntimeAnalysisEngine _analysis;
    private readonly RuntimeMetricsCollector? _runtimeCollector;
    private readonly WidgetQueryEngine _widgetEngine;
    private readonly TelemetryAnalytics _analytics;
    private readonly DashboardRateLimiter _rateLimiter;
    private readonly DashboardRateLimiter _publicRateLimiter;
    private readonly DashboardAuthService _authService;
    private readonly AlertNotificationDispatcher _notificationDispatcher;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, PublicWidgetCacheEntry> _publicWidgetCache = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<DashboardLanguageInfo> _languages;
    private readonly string _defaultLanguage;
    private readonly DashboardAssets _assets;
    private readonly string _routePrefix;
    private readonly DateTime _startedAtUtc = DateTime.UtcNow;

    public RuntimeLensDashboardMiddleware(
        RequestDelegate next,
        IOptions<DashboardOptions> options,
        IRuntimeLens engine,
        IRuntimeLensStore? store = null,
        IRuntimeAnalysisEngine? analysis = null,
        IOptions<RuntimeLensOptions>? runtimeOptions = null,
        RuntimeMetricsCollector? runtimeCollector = null,
        WidgetQueryEngine? widgetEngine = null,
        DashboardRateLimiter? rateLimiter = null,
        DashboardAuthService? authService = null,
        AlertNotificationDispatcher? notificationDispatcher = null,
        ILogger<RuntimeLensDashboardMiddleware>? logger = null)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _options = options?.Value ?? new DashboardOptions();
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _logger = logger ?? (ILogger)NullLogger.Instance;

        var coreEngine = engine as RuntimeLensEngine;
        _runtimeOptions = runtimeOptions?.Value ?? coreEngine?.Options ?? new RuntimeLensOptions();
        _store = store ?? coreEngine?.Store ?? new Storage.InMemoryStorageProvider(_runtimeOptions.Storage, _runtimeOptions.Retention);
        _analysis = analysis ?? coreEngine?.Analysis ?? new RuntimeAnalysisEngine(_runtimeOptions);
        _runtimeCollector = runtimeCollector;
        _widgetEngine = widgetEngine ?? new WidgetQueryEngine(_store, _analysis, Microsoft.Extensions.Options.Options.Create(_runtimeOptions), _runtimeCollector);
        _analytics = _widgetEngine.Analytics;
        _rateLimiter = rateLimiter ?? new DashboardRateLimiter(_options.Access.RateLimitRequestsPerMinute);
        _publicRateLimiter = new DashboardRateLimiter(Math.Max(10, _options.PublicDashboards.RateLimitRequestsPerMinute));
        _authService = authService ?? new DashboardAuthService(Microsoft.Extensions.Options.Options.Create(_options), _store, _engine);
        if (notificationDispatcher != null)
        {
            _notificationDispatcher = notificationDispatcher;
        }
        else
        {
            _notificationDispatcher = new AlertNotificationDispatcher(_runtimeOptions, _store);
            _analysis.RegisterNotificationProvider(_notificationDispatcher);
        }

        _routePrefix = (_options.RoutePrefix ?? "/runtimelens").TrimEnd('/');
        _languages = DashboardLocalization.SelectLanguages(_options.Languages);
        _defaultLanguage = DashboardLocalization.SelectDefault(_options.DefaultLanguage, _languages);
        _assets = DashboardAssets.ForLanguages(_languages);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (!_runtimeOptions.EnableDashboard || !RuntimeHelper.MatchesPathPrefix(path, _options.RoutePrefix ?? "/runtimelens"))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var relativePath = path.Substring(_routePrefix.Length);

        // Pass telemetry batch ingestion route through to MapRuntimeLensIngestion endpoint
        if (relativePath.Equals("/ingest", StringComparison.OrdinalIgnoreCase) || _runtimeOptions.Filters.IsIngestionPath(path))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // The dashboard must not show up in the telemetry it displays, including the queries it sends to a database.
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        try
        {
            await HandleAsync(context, relativePath).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The browser navigated away or started a newer request.
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            await WriteFailureAsync(context, ex).ConfigureAwait(false);
        }
    }

    private async Task WriteFailureAsync(HttpContext context, Exception exception)
    {
        var storageUnavailable = exception is DbException or TimeoutException or IOException or OperationCanceledException;
#pragma warning disable CA1848, CA2254 // Failures are rare, so a cached delegate would not pay off.
        _logger.LogError(exception, "RuntimeLens dashboard request {Path} failed.", context.Request.Path.Value);
#pragma warning restore CA1848, CA2254

        context.Response.Clear();
        ApplyDefensiveHeaders(context);
        context.Response.StatusCode = storageUnavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status500InternalServerError;
        await WriteJsonAsync(context, storageUnavailable
            ? new { error = "The telemetry store is currently not available.", code = "STORAGE_UNAVAILABLE" }
            : new { error = "The request could not be processed. The server log contains the details.", code = "INTERNAL_ERROR" }).ConfigureAwait(false);
    }

    private async Task HandleAsync(HttpContext context, string relativePath)
    {
        var method = context.Request.Method;

        if (_assets.Find(relativePath) is { } asset)
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await WriteAssetAsync(context, asset).ConfigureAwait(false);
            return;
        }

        // Hardened Public Read-Only Dashboard SPA & API routes (strictly GET, rate-limited, CSP/anti-clickjacking, scrubbed)
        if (relativePath.StartsWith("/public/", StringComparison.OrdinalIgnoreCase))
        {
            await HandlePublicDashboardPageAsync(context, relativePath.Substring("/public/".Length).Trim('/')).ConfigureAwait(false);
            return;
        }

        if (relativePath.StartsWith("/api/public/", StringComparison.OrdinalIgnoreCase))
        {
            await RoutePublicApiAsync(context, relativePath, method).ConfigureAwait(false);
            return;
        }

        // REST & SSE API routing
        if (relativePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            if (!await EnsureApiRequestAllowedAsync(context, relativePath, method).ConfigureAwait(false)) return;
            ApplyDefensiveHeaders(context);
            await RouteApiAsync(context, relativePath, method).ConfigureAwait(false);
            return;
        }

        // Serve Dashboard SPA HTML entry point
        if (!EnsureMethod(context, HttpMethods.IsGet)) return;

        ApplyDefensiveHeaders(context);
        context.Response.Headers["Content-Security-Policy"] = PageContentSecurityPolicy + "; frame-ancestors 'self'";
        var requireLogin = context.Items.ContainsKey(DashboardAuthService.RequireLoginItemKey);
        var currentUser = !requireLogin && _authService.IsUserManagementActive && context.User?.Identity?.IsAuthenticated == true
            ? BuildCurrentUserPayload(context.User)
            : null;
        await WriteHtmlAsync(context, publicToken: null, loginMode: requireLogin, currentUser).ConfigureAwait(false);
    }

    private async Task<bool> EnsureApiRequestAllowedAsync(HttpContext context, string relativePath, string method)
    {
        // CSRF guard on mutating requests (except read-only POST /api/dashboards/query which still receives header from UI)
        var isMutation = HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method);
        if (_options.Access.RequireCsrfHeader && isMutation && !relativePath.Equals("/api/dashboards/query", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(context.Request.Headers[CsrfHeaderName].ToString()))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Missing required X-RuntimeLens-CSRF header.").ConfigureAwait(false);
            return false;
        }

        // Accounts that are limited to certain services must not read or change what affects all of them.
        if (ConcernsAllServices(relativePath) && DashboardAuthService.GetAllowedServices(context.User) != null)
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "This requires access to all services.", "ALL_SERVICES_REQUIRED").ConfigureAwait(false);
            return false;
        }

        // Lightweight per-IP rate limiting on expensive / mutating endpoints
        if (IsRateLimitedEndpoint(relativePath, method) && !_rateLimiter.Allow(context.Connection.RemoteIpAddress?.ToString() ?? "local"))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers["Retry-After"] = "60";
            return false;
        }

        return true;
    }

    private async Task RouteApiAsync(HttpContext context, string relativePath, string method)
    {
        if (ResolveApiHandler(context, relativePath, method) is { } handler)
        {
            await handler().ConfigureAwait(false);
            return;
        }

        // A known address that was called with another verb is reported as such.
        var isKnown = new[] { HttpMethods.Get, HttpMethods.Post, HttpMethods.Put, HttpMethods.Delete }.Any(m => ResolveApiHandler(context, relativePath, m) != null);
        context.Response.StatusCode = isKnown ? StatusCodes.Status405MethodNotAllowed : StatusCodes.Status404NotFound;
    }

    private Func<Task>? ResolveApiHandler(HttpContext context, string relativePath, string method)
    {
        var route = relativePath.TrimEnd('/').ToLowerInvariant();
        switch (method.ToUpperInvariant())
        {
            case "GET":
                return route switch
                {
                    "/api/health" => () => WriteJsonAsync(context, new { status = (_engine as RuntimeLensEngine)?.LastStorageError is null ? "ok" : "degraded", utc = DateTime.UtcNow, storage = _store.ProviderName }),
                    "/api/auth/altcha" => () => HandleAuthAltchaApiAsync(context),
                    "/api/auth/me" => () => HandleAuthMeApiAsync(context),
                    "/api/services" => () => HandleGetServicesApiAsync(context),
                    "/api/users" => () => HandleGetUsersApiAsync(context),
                    "/api/audit" => () => HandleGetAuditApiAsync(context),
                    "/api/status" => () => HandleStatusApiAsync(context),
                    "/api/overview" => () => HandleOverviewApiAsync(context),
                    "/api/topology" => () => HandleTopologyApiAsync(context),
                    "/api/traces" => () => HandleTracesApiAsync(context),
                    "/api/compare" => () => HandleCompareApiAsync(context),
                    "/api/logs" => () => HandleLogsApiAsync(context),
                    "/api/logs/stream" => () => HandleLogStreamSseAsync(context),
                    "/api/logs/export/json" => () => HandleExportLogsAsync(context, csv: false),
                    "/api/logs/export/csv" => () => HandleExportLogsAsync(context, csv: true),
                    "/api/export/json" => () => HandleExportTracesAsync(context, csv: false),
                    "/api/export/csv" => () => HandleExportTracesAsync(context, csv: true),
                    "/api/apm/endpoints" => () => HandleApmEndpointsApiAsync(context),
                    "/api/dependencies" => () => HandleDependenciesApiAsync(context),
                    "/api/metrics" => () => HandleMetricsApiAsync(context),
                    "/api/runtime" => () => HandleRuntimeApiAsync(context),
                    "/api/exceptions" => () => HandleExceptionsApiAsync(context),
                    "/api/alerts" => () => HandleAlertsApiAsync(context),
                    "/api/alerts/rules" => () => WriteJsonAsync(context, _analysis.GetRuleDefinitions()),
                    "/api/alerts/notifications" => () => HandleGetNotificationSettingsApiAsync(context),
                    "/api/dashboards" => () => HandleGetDashboardsApiAsync(context),
                    "/api/settings" => () => HandleSettingsApiAsync(context),
                    _ when TryGetId(relativePath, "/api/traces/", string.Empty, out var id) => () => HandleTraceByIdApiAsync(context, id),
                    _ when TryGetId(relativePath, "/api/dashboards/", string.Empty, out var id) => () => HandleGetDashboardByIdApiAsync(context, id),
                    _ => null
                };

            case "POST":
                return route switch
                {
                    "/api/auth/login" => () => HandleAuthLoginApiAsync(context),
                    "/api/auth/logout" => () => HandleAuthLogoutApiAsync(context),
                    "/api/users" => () => HandleCreateUserApiAsync(context),
                    "/api/alerts/clear" => () => HandleClearAlertsApiAsync(context),
                    "/api/alerts/notifications/channels" => () => HandleUpsertNotificationChannelApiAsync(context, null),
                    "/api/alerts/notifications/test" => () => HandleTestNotificationApiAsync(context),
                    "/api/alerts/notifications/preview-email" => () => HandlePreviewEmailTemplateApiAsync(context),
                    "/api/dashboards" => () => HandleSaveDashboardApiAsync(context, null),
                    "/api/dashboards/query" => () => HandleDashboardWidgetQueryAsync(context),
                    "/api/clear" => () => HandleClearAllApiAsync(context),
                    _ when TryGetId(relativePath, "/api/dashboards/", "/share", out var id) => () => HandleConfigureDashboardShareAsync(context, id),
                    _ when TryGetId(relativePath, "/api/alerts/", "/acknowledge", out var id) => () => HandleAcknowledgeAlertApiAsync(context, id),
                    _ => null
                };

            case "PUT":
                return route switch
                {
                    "/api/auth/profile" => () => HandleUpdateProfileApiAsync(context),
                    "/api/alerts/notifications" => () => HandleSaveNotificationSettingsApiAsync(context),
                    "/api/alerts/notifications/settings" => () => HandleUpdateNotificationGlobalSettingsApiAsync(context),
                    _ when TryGetId(relativePath, "/api/users/", string.Empty, out var id) => () => HandleUpdateUserApiAsync(context, id),
                    _ when TryGetId(relativePath, "/api/alerts/notifications/channels/", string.Empty, out var id) => () => HandleUpsertNotificationChannelApiAsync(context, id),
                    _ when TryGetId(relativePath, "/api/dashboards/", string.Empty, out var id) => () => HandleSaveDashboardApiAsync(context, id),
                    _ => null
                };

            case "DELETE":
                return route switch
                {
                    _ when TryGetId(relativePath, "/api/users/", string.Empty, out var id) => () => HandleDeleteUserApiAsync(context, id),
                    _ when TryGetId(relativePath, "/api/alerts/notifications/channels/", string.Empty, out var id) => () => HandleDeleteNotificationChannelApiAsync(context, id),
                    _ when TryGetId(relativePath, "/api/dashboards/", string.Empty, out var id) => () => HandleDeleteDashboardApiAsync(context, id),
                    _ => null
                };

            default:
                return null;
        }
    }

    /// <summary>Extracts the identifier between a prefix and an optional suffix of a route.</summary>
    private static bool TryGetId(string path, string prefix, string suffix, out string id)
    {
        id = string.Empty;
        var trimmed = path.TrimEnd('/');
        if (trimmed.Length <= prefix.Length + suffix.Length ||
            !trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        id = Uri.UnescapeDataString(trimmed.Substring(prefix.Length, trimmed.Length - prefix.Length - suffix.Length).Trim('/'));
        return id.Length > 0;
    }

    /// <summary>Resolves time range, dimensions, and the services the signed-in account may see. Returns null after answering with 403.</summary>
    private static async Task<AnalyticsScope?> ResolveScopeAsync(HttpContext context)
    {
        var (fromUtc, toUtc, service, environment, instance) = ParseGlobalFilters(context);
        var allowed = DashboardAuthService.GetAllowedServices(context.User);
        if (allowed != null && service.Length > 0 && !allowed.Contains(service))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Access to the requested service is not permitted for your account.").ConfigureAwait(false);
            return null;
        }

        return new AnalyticsScope(fromUtc, toUtc, service, environment, instance, allowed);
    }

    private static (DateTime? FromUtc, DateTime? ToUtc, string Service, string Env, string Instance) ParseGlobalFilters(HttpContext context)
    {
        var q = context.Request.Query;
        var range = q["range"].ToString();
        var fromUtc = ParseTimestamp(q["from"]);
        var toUtc = ParseTimestamp(q["to"]);
        if (fromUtc > toUtc) (fromUtc, toUtc) = (toUtc, fromUtc);

        if (!fromUtc.HasValue && !string.IsNullOrWhiteSpace(range) && !range.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            var (resolvedFrom, resolvedTo) = ResolveRelativeRangeUtc(range, DateTime.UtcNow);
            fromUtc = resolvedFrom;
            toUtc ??= resolvedTo;
        }

        return (fromUtc, toUtc, q["service"].ToString().Trim(), q["env"].ToString().Trim(), q["instance"].ToString().Trim());
    }

    private static DateTime? ParseTimestamp(string? value)
        => DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

    internal static (DateTime? FromUtc, DateTime? ToUtc) ResolveRelativeRangeUtc(string range, DateTime nowUtc)
    {
        var normalized = range.Trim().ToLowerInvariant();
        if (normalized == "today")
            return (nowUtc.Date, null);

        if (normalized == "yesterday")
            return (nowUtc.Date.AddDays(-1), nowUtc.Date.AddTicks(-1));

        if (normalized == "week" || normalized == "this_week")
        {
            var diff = (7 + (nowUtc.DayOfWeek - DayOfWeek.Monday)) % 7;
            return (nowUtc.Date.AddDays(-diff), null);
        }

        // Dynamic relative syntax: "<N>m", "<N>h", "<N>d" (e.g. 5m, 15m, 30m, 1h, 3h, 12h, 24h, 7d, 30d)
        if (normalized.Length >= 2)
        {
            var unit = normalized[^1];
            var numberPart = normalized.Substring(0, normalized.Length - 1);
            if (int.TryParse(numberPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) && amount > 0)
            {
                return unit switch
                {
                    'm' => (nowUtc.AddMinutes(-Math.Min(amount, 10080)), null),
                    'h' => (nowUtc.AddHours(-Math.Min(amount, 720)), null),
                    'd' => (nowUtc.AddDays(-Math.Min(amount, 365)), null),
                    _ => (null, null)
                };
            }
        }

        return (null, null);
    }

    private static bool QueryFlag(HttpContext context, string name) => bool.TryParse(context.Request.Query[name], out var value) && value;

    private static int QueryInt(HttpContext context, string name, int fallback, int min, int max)
        => Math.Clamp(int.TryParse(context.Request.Query[name], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback, min, max);

    private static bool EnsureMethod(HttpContext context, Func<string, bool> predicate)
    {
        if (predicate(context.Request.Method)) return true;
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        return false;
    }

    /// <summary>Notification channels receive the alerts of every service, and the audit log mentions all of them.</summary>
    private static bool ConcernsAllServices(string relativePath)
        => relativePath.TrimEnd('/').Equals("/api/clear", StringComparison.OrdinalIgnoreCase) ||
           relativePath.TrimEnd('/').Equals("/api/audit", StringComparison.OrdinalIgnoreCase) ||
           relativePath.StartsWith("/api/alerts/notifications", StringComparison.OrdinalIgnoreCase);

    private static bool IsRateLimitedEndpoint(string relativePath, string method)
        => relativePath.StartsWith("/api/export/", StringComparison.OrdinalIgnoreCase) ||
           relativePath.StartsWith("/api/logs/export/", StringComparison.OrdinalIgnoreCase) ||
           relativePath.Equals("/api/clear", StringComparison.OrdinalIgnoreCase) ||
           relativePath.Equals("/api/alerts/clear", StringComparison.OrdinalIgnoreCase) ||
           relativePath.StartsWith("/api/alerts/notifications/test", StringComparison.OrdinalIgnoreCase) ||
           (HttpMethods.IsPost(method) && relativePath.StartsWith("/api/dashboards", StringComparison.OrdinalIgnoreCase) &&
            !relativePath.Equals("/api/dashboards/query", StringComparison.OrdinalIgnoreCase));

    private static void ApplyDefensiveHeaders(HttpContext context)
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Cache-Control"] = "no-store";
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private static Task WriteJsonAsync<T>(HttpContext context, T payload)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsJsonAsync(payload, ApiJsonOptions, context.RequestAborted);
    }

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string message, string? code = null)
    {
        context.Response.StatusCode = statusCode;
        return WriteJsonAsync(context, new { error = message, code });
    }

    /// <summary>Reads a request body and throws <see cref="JsonException"/> when it is malformed.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API request deserialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API request deserialization.")]
    private static ValueTask<T?> ReadJsonAsync<T>(HttpContext context)
        => JsonSerializer.DeserializeAsync<T>(context.Request.Body, ApiJsonOptions, context.RequestAborted);
}
