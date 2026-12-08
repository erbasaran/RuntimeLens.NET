using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Dashboard.Localization;
using RuntimeLens.Dashboard.Options;
using RuntimeLens.Dashboard.Security;
using RuntimeLens.Dashboard.Services;
using RuntimeLens.Exporters;
using RuntimeLens.Metrics;
using RuntimeLens.Options;
using RuntimeLens.Security;
using RuntimeLens.Utils;

namespace RuntimeLens.Dashboard.Middleware;

/// <summary>
/// ASP.NET Core middleware serving the embedded zero-CDN RuntimeLens Dashboard SPA,
/// static assets, and bounded REST/SSE observability APIs strictly through storage/engine abstractions.
/// </summary>
public sealed class RuntimeLensDashboardMiddleware
{
    private const string CsrfHeaderName = "X-RuntimeLens-CSRF";

    private static readonly JsonSerializerOptions ApiJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters =
        {
            new JsonStringEnumConverter<WidgetType>(),
            new JsonStringEnumConverter<WidgetDataSource>(),
            new JsonStringEnumConverter<LogSeverity>(),
            new JsonStringEnumConverter<AlertSeverity>(),
            new JsonStringEnumConverter<AlertState>(),
            new JsonStringEnumConverter<AlertConditionType>(),
            new JsonStringEnumConverter<AlertOperator>(),
            new JsonStringEnumConverter<MetricType>(),
            new JsonStringEnumConverter<DashboardUserRole>(),
            new JsonStringEnumConverter<NotificationChannelType>()
        }
    };

    private static readonly Regex PublicTokenPattern = new(@"^pub_[A-Za-z0-9_-]{16,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex UsernamePattern = new(@"^[A-Za-z0-9._-]{3,40}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly (string Code, TimeSpan Duration)[] PublicTimeRangeLadder =
    {
        ("5m", TimeSpan.FromMinutes(5)),
        ("15m", TimeSpan.FromMinutes(15)),
        ("30m", TimeSpan.FromMinutes(30)),
        ("1h", TimeSpan.FromHours(1)),
        ("3h", TimeSpan.FromHours(3)),
        ("6h", TimeSpan.FromHours(6)),
        ("12h", TimeSpan.FromHours(12)),
        ("24h", TimeSpan.FromHours(24)),
        ("7d", TimeSpan.FromDays(7))
    };

    private sealed class PublicWidgetCacheEntry
    {
        public required WidgetQueryResult Result { get; init; }
        public required DateTime ExpiresAtUtc { get; init; }
    }

    private sealed class DashboardShareRequest
    {
        public bool Enabled { get; set; }
        public int? ExpiresInHours { get; set; }
        public string? MaxTimeRange { get; set; }
        public bool? AllowTimeRangeSelection { get; set; }
        public bool RotateToken { get; set; }
    }

    private sealed class LoginRequest
    {
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string? Altcha { get; set; }
    }

    private sealed class CreateUserRequest
    {
        public string Username { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string Role { get; set; } = nameof(DashboardUserRole.Viewer);
        public bool? AllServicesAccess { get; set; }
        public List<string>? AllowedServices { get; set; }
    }

    private sealed class UpdateUserRequest
    {
        public string? DisplayName { get; set; }
        public string? Password { get; set; }
        public string? Role { get; set; }
        public bool? IsActive { get; set; }
        public bool? AllServicesAccess { get; set; }
        public List<string>? AllowedServices { get; set; }
    }

    private sealed class UpdateProfileRequest
    {
        public string? DisplayName { get; set; }
        public string? CurrentPassword { get; set; }
        public string? NewPassword { get; set; }
    }

    private sealed class NotificationTestRequest
    {
        public string Channel { get; set; } = string.Empty;
        public string? ChannelId { get; set; }
        public AlertNotificationChannel? ChannelConfig { get; set; }
        public AlertNotificationSettings? Settings { get; set; }
    }

    private sealed class NotificationCooldownRequest
    {
        public int DefaultCooldownMinutes { get; set; }
    }

    private readonly RequestDelegate _next;
    private readonly DashboardOptions _options;
    private readonly RuntimeLensOptions _runtimeOptions;
    private readonly IRuntimeLens _engine;
    private readonly IRuntimeLensStore _store;
    private readonly IRuntimeAnalysisEngine _analysis;
    private readonly RuntimeMetricsCollector? _runtimeCollector;
    private readonly WidgetQueryEngine _widgetEngine;
    private readonly DashboardRateLimiter _rateLimiter;
    private readonly DashboardRateLimiter _publicRateLimiter;
    private readonly DashboardAuthService _authService;
    private readonly AlertNotificationDispatcher _notificationDispatcher;
    private readonly ConcurrentDictionary<string, PublicWidgetCacheEntry> _publicWidgetCache = new(StringComparer.Ordinal);
    private readonly string _staticBaseHtml;
    private readonly string _stylesCss;
    private readonly string _appJs;
    private readonly byte[] _iconPng;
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
        AlertNotificationDispatcher? notificationDispatcher = null)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _options = options?.Value ?? new DashboardOptions();
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));

        var coreEngine = engine as RuntimeLensEngine;
        _runtimeOptions = runtimeOptions?.Value ?? coreEngine?.Options ?? new RuntimeLensOptions();
        _store = store ?? coreEngine?.Store ?? new Storage.InMemoryStorageProvider(_runtimeOptions.Storage, _runtimeOptions.Retention);
        _analysis = analysis ?? coreEngine?.Analysis ?? new RuntimeAnalysisEngine(_runtimeOptions);
        _runtimeCollector = runtimeCollector;
        _widgetEngine = widgetEngine ?? new WidgetQueryEngine(_store, _analysis, Microsoft.Extensions.Options.Options.Create(_runtimeOptions), _runtimeCollector);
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

        var assembly = Assembly.GetExecutingAssembly();
        var rawHtml = LoadEmbeddedResource(assembly, "RuntimeLens.Dashboard.Assets.index.html")
            ?? LoadEmbeddedResource(assembly, "RuntimeLens.Dashboard.Assets.dashboard.html")
            ?? "<html><body><h1>Dashboard asset missing.</h1></body></html>";

        _stylesCss = LoadEmbeddedResource(assembly, "RuntimeLens.Dashboard.Assets.styles.css") ?? string.Empty;
        _appJs = LoadEmbeddedResource(assembly, "RuntimeLens.Dashboard.Assets.app.js") ?? string.Empty;
        _iconPng = LoadEmbeddedBytes(assembly, "RuntimeLens.Dashboard.Assets.icon.png") ?? Array.Empty<byte>();

        _staticBaseHtml = PrepareStaticBaseHtml(rawHtml, _options, _runtimeOptions.Filters.SlowRequestThresholdMs, _authService.IsUserManagementActive);
    }

    private static string? LoadEmbeddedResource(Assembly assembly, string resourceName)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static byte[]? LoadEmbeddedBytes(Assembly assembly, string resourceName)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null) return null;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!_runtimeOptions.EnableDashboard)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var routePrefix = (_options.RoutePrefix ?? "/runtimelens").TrimEnd('/');

        if (!RuntimeHelper.MatchesPathPrefix(path, routePrefix))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var relativePath = path.Length > routePrefix.Length ? path.Substring(routePrefix.Length) : string.Empty;

        // Pass telemetry batch ingestion route through to MapRuntimeLensIngestion endpoint
        if (relativePath.Equals("/ingest", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var method = context.Request.Method;

        // Embedded static assets (zero CDN)
        if (relativePath.Equals("/assets/styles.css", StringComparison.OrdinalIgnoreCase))
        {
            if (!HttpMethods.IsGet(method)) { context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed; return; }
            ApplyDefensiveHeaders(context, isAsset: true);
            context.Response.ContentType = "text/css; charset=utf-8";
            await context.Response.WriteAsync(_stylesCss, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/assets/app.js", StringComparison.OrdinalIgnoreCase))
        {
            if (!HttpMethods.IsGet(method)) { context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed; return; }
            ApplyDefensiveHeaders(context, isAsset: true);
            context.Response.ContentType = "application/javascript; charset=utf-8";
            await context.Response.WriteAsync(_appJs, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/assets/icon.png", StringComparison.OrdinalIgnoreCase) ||
            relativePath.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase))
        {
            if (!HttpMethods.IsGet(method)) { context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed; return; }
            if (_iconPng.Length == 0) { context.Response.StatusCode = StatusCodes.Status404NotFound; return; }
            ApplyDefensiveHeaders(context, isAsset: true);
            context.Response.ContentType = "image/png";
            await context.Response.Body.WriteAsync(_iconPng, 0, _iconPng.Length, context.RequestAborted).ConfigureAwait(false);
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
            // CSRF guard on mutating requests (except read-only POST /api/dashboards/query which still receives header from UI)
            if (_options.Access.RequireCsrfHeader &&
                (HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method)) &&
                !relativePath.Equals("/api/dashboards/query", StringComparison.OrdinalIgnoreCase))
            {
                if (!context.Request.Headers.TryGetValue(CsrfHeaderName, out var csrfVal) || string.IsNullOrWhiteSpace(csrfVal))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{\"error\":\"Missing required X-RuntimeLens-CSRF header.\"}", context.RequestAborted).ConfigureAwait(false);
                    return;
                }
            }

            // Lightweight per-IP rate limiting on expensive / mutating endpoints
            if (IsRateLimitedEndpoint(relativePath, method))
            {
                var clientKey = context.Connection.RemoteIpAddress?.ToString() ?? "local";
                if (!_rateLimiter.Allow(clientKey))
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    context.Response.Headers["Retry-After"] = "60";
                    return;
                }
            }

            await RouteApiAsync(context, relativePath, method).ConfigureAwait(false);
            return;
        }

        // Serve Dashboard SPA HTML entry point
        if (!HttpMethods.IsGet(method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        ApplyDefensiveHeaders(context, isAsset: false);
        var requireLogin = context.Items.ContainsKey(DashboardAuthService.RequireLoginItemKey);
        var currentUser = !requireLogin && _authService.IsUserManagementActive && context.User?.Identity?.IsAuthenticated == true
            ? BuildCurrentUserPayload(context.User)
            : null;
        var html = RenderDashboardHtml(publicMode: false, publicToken: string.Empty, loginMode: requireLogin, currentUser: currentUser);
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(html, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task RouteApiAsync(HttpContext context, string relativePath, string method)
    {
        if (relativePath.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            ApplyDefensiveHeaders(context, isAsset: false);
            await WriteJsonAsync(context, new
            {
                status = "ok",
                utc = DateTime.UtcNow,
                storage = _store.ProviderName
            }).ConfigureAwait(false);
            return;
        }
        if (relativePath.Equals("/api/auth/altcha", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleAuthAltchaApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsPost)) return;
            await HandleAuthLoginApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsPost)) return;
            await HandleAuthLogoutApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/auth/me", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleAuthMeApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/auth/profile", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsPut)) return;
            await HandleUpdateProfileApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/services", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleGetServicesApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/users", StringComparison.OrdinalIgnoreCase))
        {
            if (HttpMethods.IsGet(method))
            {
                await HandleGetUsersApiAsync(context).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsPost(method))
            {
                await HandleCreateUserApiAsync(context).ConfigureAwait(false);
                return;
            }
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (relativePath.StartsWith("/api/users/", StringComparison.OrdinalIgnoreCase))
        {
            var userId = Uri.UnescapeDataString(relativePath.Substring("/api/users/".Length).Trim('/'));
            if (HttpMethods.IsPut(method))
            {
                await HandleUpdateUserApiAsync(context, userId).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsDelete(method))
            {
                await HandleDeleteUserApiAsync(context, userId).ConfigureAwait(false);
                return;
            }
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (relativePath.Equals("/api/audit", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleGetAuditApiAsync(context).ConfigureAwait(false);
            return;
        }
        if (relativePath.Equals("/api/overview", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleOverviewApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/traces", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleTracesApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.StartsWith("/api/traces/", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            var id = Uri.UnescapeDataString(relativePath.Substring("/api/traces/".Length).Trim('/'));
            await HandleTraceByIdApiAsync(context, id).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/compare", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleCompareApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/logs", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleLogsApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/logs/stream", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleLogStreamSseAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/logs/export/json", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleExportLogsJsonAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/logs/export/csv", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleExportLogsCsvAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/apm/endpoints", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleApmEndpointsApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/dependencies", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleDependenciesApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/metrics", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleMetricsApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/runtime", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleRuntimeApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/exceptions", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleExceptionsApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/alerts", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleAlertsApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/alerts/rules", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleAlertRulesApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/alerts/clear", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsPost)) return;
            await HandleClearAlertsApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/alerts/notifications", StringComparison.OrdinalIgnoreCase))
        {
            if (HttpMethods.IsGet(method))
            {
                await HandleGetNotificationSettingsApiAsync(context).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsPut(method))
            {
                await HandleSaveNotificationSettingsApiAsync(context).ConfigureAwait(false);
                return;
            }
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (relativePath.Equals("/api/alerts/notifications/settings", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsPut)) return;
            await HandleUpdateNotificationGlobalSettingsApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/alerts/notifications/channels", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsPost)) return;
            await HandleUpsertNotificationChannelApiAsync(context, null).ConfigureAwait(false);
            return;
        }

        if (relativePath.StartsWith("/api/alerts/notifications/channels/", StringComparison.OrdinalIgnoreCase))
        {
            var channelId = Uri.UnescapeDataString(relativePath.Substring("/api/alerts/notifications/channels/".Length).Trim('/'));
            if (HttpMethods.IsPut(method))
            {
                await HandleUpsertNotificationChannelApiAsync(context, channelId).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsDelete(method))
            {
                await HandleDeleteNotificationChannelApiAsync(context, channelId).ConfigureAwait(false);
                return;
            }
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (relativePath.Equals("/api/alerts/notifications/test", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsPost)) return;
            await HandleTestNotificationApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/alerts/notifications/preview-email", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsPost)) return;
            await HandlePreviewEmailTemplateApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.StartsWith("/api/alerts/", StringComparison.OrdinalIgnoreCase) &&
            relativePath.EndsWith("/acknowledge", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsPost)) return;
            var middle = relativePath.Substring("/api/alerts/".Length);
            var alertId = Uri.UnescapeDataString(middle.Substring(0, middle.Length - "/acknowledge".Length).Trim('/'));
            await HandleAcknowledgeAlertApiAsync(context, alertId).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/dashboards/query", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsPost)) return;
            await HandleDashboardWidgetQueryAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/dashboards", StringComparison.OrdinalIgnoreCase))
        {
            if (HttpMethods.IsGet(method))
            {
                await HandleGetDashboardsApiAsync(context).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsPost(method))
            {
                await HandleSaveDashboardApiAsync(context, null).ConfigureAwait(false);
                return;
            }
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (relativePath.StartsWith("/api/dashboards/", StringComparison.OrdinalIgnoreCase))
        {
            var tail = relativePath.Substring("/api/dashboards/".Length).Trim('/');
            if (tail.EndsWith("/share", StringComparison.OrdinalIgnoreCase))
            {
                if (!EnsureMethod(context, HttpMethods.IsPost)) return;
                var shareDashId = Uri.UnescapeDataString(tail.Substring(0, tail.Length - "/share".Length).Trim('/'));
                await HandleConfigureDashboardShareAsync(context, shareDashId).ConfigureAwait(false);
                return;
            }

            var dashId = Uri.UnescapeDataString(tail);
            if (HttpMethods.IsGet(method))
            {
                await HandleGetDashboardByIdApiAsync(context, dashId).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsPut(method))
            {
                await HandleSaveDashboardApiAsync(context, dashId).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsDelete(method))
            {
                await HandleDeleteDashboardApiAsync(context, dashId).ConfigureAwait(false);
                return;
            }
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (relativePath.Equals("/api/settings", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleSettingsApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/clear", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsPost)) return;
            await HandleClearAllApiAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/export/json", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleExportJsonAsync(context).ConfigureAwait(false);
            return;
        }

        if (relativePath.Equals("/api/export/csv", StringComparison.OrdinalIgnoreCase))
        {
            if (!EnsureMethod(context, HttpMethods.IsGet)) return;
            await HandleExportCsvAsync(context).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleOverviewApiAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return;
        var (fromUtc, toUtc, service, env, instance, allowedServices) = (scoped.FromUtc, scoped.ToUtc, scoped.Service, scoped.Env, scoped.Instance, scoped.AllowedServices);

        var activeAlerts = FilterByAllowedServices(_analysis.GetActiveAlerts(), a => a.ServiceName, allowedServices);
        var slowThresholdMs = _runtimeOptions.Filters.SlowRequestThresholdMs;

        // High-scale fast path: for multi-day / 1-year windows (> 48h), serve pre-aggregated hourly rollups in < 5ms
        if (_store is ITelemetryRollupStore rollupStore &&
            fromUtc.HasValue &&
            ((toUtc ?? DateTime.UtcNow) - fromUtc.Value) > TimeSpan.FromHours(48))
        {
            var rawRollups = await rollupStore.GetHourlyRollupsAsync(fromUtc, toUtc, service, env, instance, context.RequestAborted).ConfigureAwait(false);
            var rollups = FilterByAllowedServices(rawRollups, r => r.ServiceName, allowedServices);
            if (rollups.Count > 0)
            {
                await WriteRollupOverviewAsync(context, rollups, fromUtc.Value, toUtc ?? DateTime.UtcNow, service, env, instance, activeAlerts, slowThresholdMs, allowedServices).ConfigureAwait(false);
                return;
            }
        }

        var maxLoad = Math.Max(1000, Math.Min(10000, _runtimeOptions.Storage.MaxSnapshotsInMemory));
        var rawTraces = allowedServices is { Count: 0 }
            ? (IReadOnlyList<TraceSnapshot>)Array.Empty<TraceSnapshot>()
            : await _store.GetTracesInRangeAsync(fromUtc, toUtc, service, env, instance, maxLoad, context.RequestAborted).ConfigureAwait(false);
        var traces = FilterByAllowedServices(rawTraces, t => t.ServiceName, allowedServices);

        var rootTraces = traces.Where(t => string.IsNullOrEmpty(t.ParentSpanId)).ToList();
        if (rootTraces.Count == 0 && traces.Count > 0)
        {
            rootTraces = traces.ToList();
        }

        var total = rootTraces.Count;
        var sortedDurations = rootTraces.Select(t => t.DurationMs).OrderBy(d => d).ToArray();
        var avgLatency = total > 0 ? Math.Round(sortedDurations.Average(), 2) : 0.0;
        var p50Latency = ComputePercentile(sortedDurations, 50);
        var p95Latency = ComputePercentile(sortedDurations, 95);
        var p99Latency = ComputePercentile(sortedDurations, 99);
        var maxLatency = total > 0 ? Math.Round(sortedDurations[^1], 2) : 0.0;
        var totalMem = rootTraces.Sum(t => t.MemoryAllocatedBytes);
        var errorCount = rootTraces.Count(IsErrorTrace);
        var successCount = Math.Max(0, total - errorCount);
        var errorRatePercent = total > 0 ? Math.Round((double)errorCount / total * 100.0, 2) : 0.0;
        var slowCount = rootTraces.Count(t => t.DurationMs >= slowThresholdMs);
        var exceptionCount = traces.Count(t => t.Exception != null);

        double rps = 0.0;
        if (total > 0)
        {
            var minTs = fromUtc ?? rootTraces.Min(t => t.StartTimestampUtc);
            var maxTs = toUtc ?? DateTime.UtcNow;
            var elapsedSec = Math.Max(1.0, (maxTs - minTs).TotalSeconds);
            rps = Math.Round(total / elapsedSec, 2);
        }

        var categoryBreakdown = traces
            .GroupBy(t => string.IsNullOrWhiteSpace(t.Category) ? "General" : t.Category, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                category = g.First().Category,
                count = g.Count(),
                avgLatencyMs = Math.Round(g.Average(x => x.DurationMs), 2),
                errorCount = g.Count(IsErrorTrace)
            })
            .OrderByDescending(c => c.count)
            .ToList();

        var groupedOps = rootTraces
            .GroupBy(t => string.IsNullOrEmpty(t.Endpoint) ? t.OperationName : t.Endpoint, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var durs = g.Select(x => x.DurationMs).OrderBy(d => d).ToArray();
                return new
                {
                    operationName = g.First().Endpoint is { Length: > 0 } ep ? ep : g.First().OperationName,
                    category = g.First().Category,
                    count = g.Count(),
                    avgLatencyMs = Math.Round(durs.Average(), 2),
                    p95LatencyMs = ComputePercentile(durs, 95),
                    maxLatencyMs = Math.Round(durs[^1], 2),
                    errorCount = g.Count(IsErrorTrace),
                    avgMemoryBytes = (long)g.Average(x => x.MemoryAllocatedBytes)
                };
            })
            .ToList();

        var topSlowOperations = groupedOps.OrderByDescending(op => op.avgLatencyMs).Take(6).ToList();
        var topBusiestOperations = groupedOps.OrderByDescending(op => op.count).Take(6).ToList();

        var recentTimeline = rootTraces
            .OrderByDescending(t => t.StartTimestampUtc)
            .Take(40)
            .Reverse()
            .Select(t => new
            {
                traceId = t.TraceId,
                spanId = t.SpanId,
                operationName = string.IsNullOrEmpty(t.Endpoint) ? t.OperationName : t.Endpoint,
                category = t.Category,
                startTimestampUtc = t.StartTimestampUtc,
                durationMs = Math.Round(t.DurationMs, 2),
                memoryAllocatedBytes = t.MemoryAllocatedBytes,
                hasError = IsErrorTrace(t),
                isSlow = t.DurationMs >= slowThresholdMs
            })
            .ToList();

        var recentErrors = traces
            .Where(IsErrorTrace)
            .OrderByDescending(t => t.StartTimestampUtc)
            .Take(8)
            .Select(t => new
            {
                traceId = t.TraceId,
                spanId = t.SpanId,
                operationName = t.OperationName,
                exceptionType = t.Exception?.Type ?? $"HTTP {t.HttpStatusCode}",
                message = t.Exception?.Message ?? t.HttpDetails?.ErrorMessage ?? "Request failed",
                timestampUtc = t.StartTimestampUtc
            })
            .ToList();

        var liveRuntime = _runtimeCollector?.Collect();
        var runtime = new
        {
            cpuUsagePercent = liveRuntime?.CpuUsagePercent ?? 0.0,
            gcHeapBytes = liveRuntime?.ManagedHeapBytes ?? GC.GetTotalMemory(false),
            workingSetBytes = liveRuntime?.WorkingSetBytes ?? Environment.WorkingSet,
            privateMemoryBytes = liveRuntime?.PrivateMemoryBytes ?? 0L,
            allocationRateBytesPerSec = liveRuntime?.AllocationRateBytesPerSec ?? 0.0,
            gen0Collections = liveRuntime?.Gen0Collections ?? GC.CollectionCount(0),
            gen1Collections = liveRuntime?.Gen1Collections ?? GC.CollectionCount(1),
            gen2Collections = liveRuntime?.Gen2Collections ?? GC.CollectionCount(2),
            lohSizeBytes = liveRuntime?.LohSizeBytes ?? 0L,
            gcPauseTimePercentage = liveRuntime?.GcPauseTimePercentage ?? 0.0,
            threadCount = liveRuntime?.ThreadPoolWorkerThreads ?? ThreadPool.ThreadCount,
            completionPortThreads = liveRuntime?.ThreadPoolCompletionPortThreads ?? 0,
            pendingWorkItems = liveRuntime?.ThreadPoolQueueLength ?? ThreadPool.PendingWorkItemCount,
            processExceptionCount = liveRuntime?.ExceptionCount ?? 0L,
            uptimeSeconds = liveRuntime?.UptimeSeconds ?? Math.Max(0, (long)(DateTime.UtcNow - _startedAtUtc).TotalSeconds),
            frameworkDescription = RuntimeInformation.FrameworkDescription,
            osDescription = RuntimeInformation.OSDescription,
            processorCount = Environment.ProcessorCount,
            storageMode = _store.ProviderName,
            samplingRate = _runtimeOptions.Sampling.Rate
        };

        // Available global filter dimensions (scoped to user's permitted services)
        var allServices = allowedServices != null
            ? allowedServices.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList()
            : traces.Select(t => t.ServiceName).Where(s => !string.IsNullOrWhiteSpace(s)).Append(_runtimeOptions.ServiceName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).ToList();
        var allEnvs = traces.Select(t => t.Environment).Where(s => !string.IsNullOrWhiteSpace(s)).Append(_runtimeOptions.Environment).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).ToList();
        var allInstances = traces.Select(t => t.InstanceId).Where(s => !string.IsNullOrWhiteSpace(s)).Append(_runtimeOptions.InstanceId).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).ToList();

        var overview = new
        {
            totalTraces = total,
            successCount,
            rps,
            avgLatencyMs = avgLatency,
            p50LatencyMs = p50Latency,
            p95LatencyMs = p95Latency,
            p99LatencyMs = p99Latency,
            maxLatencyMs = maxLatency,
            activeAlerts = activeAlerts.Count,
            memoryAllocatedBytes = totalMem,
            errorCount,
            errorRatePercent,
            exceptionCount,
            slowCount,
            slowThresholdMs,
            categoryBreakdown,
            topSlowOperations,
            topBusiestOperations,
            recentTimeline,
            recentErrors,
            recentAlerts = activeAlerts.Take(5).Select(a => new
            {
                id = a.Id,
                ruleName = a.RuleName,
                message = a.Message,
                severity = a.Severity.ToString(),
                state = a.State.ToString(),
                traceId = a.TraceId,
                timestampUtc = a.TimestampUtc
            }),
            runtime,
            pipelineStats = _engine.GetPipelineStats(),
            dimensions = new { services = allServices, environments = allEnvs, instances = allInstances }
        };

        await WriteJsonAsync(context, overview).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleTracesApiAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return;
        var (fromUtc, toUtc, service, env, instance, allowedServices) = (scoped.FromUtc, scoped.ToUtc, scoped.Service, scoped.Env, scoped.Instance, scoped.AllowedServices);

        var query = context.Request.Query["query"].ToString();
        var category = context.Request.Query["category"].ToString();
        var endpoint = context.Request.Query["endpoint"].ToString();
        var page = int.TryParse(context.Request.Query["page"], out var p) ? Math.Max(1, p) : 1;
        var pageSize = int.TryParse(context.Request.Query["pageSize"], out var ps) ? Math.Clamp(ps, 1, 200) : 25;
        var onlySlow = bool.TryParse(context.Request.Query["onlySlow"], out var s) && s;
        var onlyErrors = bool.TryParse(context.Request.Query["onlyErrors"], out var e) && e;
        var sortBy = context.Request.Query["sortBy"].ToString();
        var sortDesc = !bool.TryParse(context.Request.Query["sortDesc"], out var sd) || sd;

        if (allowedServices is { Count: 0 })
        {
            await WriteJsonAsync(context, new PagedQueryResult<TraceSnapshot> { Items = Array.Empty<TraceSnapshot>(), TotalCount = 0, Page = page, PageSize = pageSize }).ConfigureAwait(false);
            return;
        }

        if (allowedServices != null && string.IsNullOrEmpty(service))
        {
            // Multi-service restricted user requesting unfiltered traces: fetch wide range and scope accurately
            var allInRange = await _store.GetTracesInRangeAsync(fromUtc, toUtc, null, env, instance, 5000, context.RequestAborted).ConfigureAwait(false);
            var filtered = FilterByAllowedServices(allInRange, t => t.ServiceName, allowedServices)
                .Where(t => string.IsNullOrEmpty(t.ParentSpanId));

            if (!string.IsNullOrWhiteSpace(category))
                filtered = filtered.Where(t => t.Category.Equals(category.Trim(), StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(endpoint))
                filtered = filtered.Where(t => t.Endpoint.Contains(endpoint.Trim(), StringComparison.OrdinalIgnoreCase) || t.OperationName.Contains(endpoint.Trim(), StringComparison.OrdinalIgnoreCase));
            if (onlySlow)
                filtered = filtered.Where(t => t.DurationMs >= _runtimeOptions.Filters.SlowRequestThresholdMs);
            if (onlyErrors)
                filtered = filtered.Where(IsErrorTrace);
            if (!string.IsNullOrWhiteSpace(query))
            {
                var qText = query.Trim();
                filtered = filtered.Where(t =>
                    t.OperationName.Contains(qText, StringComparison.OrdinalIgnoreCase) ||
                    t.Endpoint.Contains(qText, StringComparison.OrdinalIgnoreCase) ||
                    t.TraceId.Contains(qText, StringComparison.OrdinalIgnoreCase) ||
                    t.ServiceName.Contains(qText, StringComparison.OrdinalIgnoreCase) ||
                    (t.Exception?.Message.Contains(qText, StringComparison.OrdinalIgnoreCase) ?? false));
            }

            var ordered = (sortBy ?? "Date").ToLowerInvariant() switch
            {
                "duration" => sortDesc ? filtered.OrderByDescending(t => t.DurationMs) : filtered.OrderBy(t => t.DurationMs),
                "memory" => sortDesc ? filtered.OrderByDescending(t => t.MemoryAllocatedBytes) : filtered.OrderBy(t => t.MemoryAllocatedBytes),
                _ => sortDesc ? filtered.OrderByDescending(t => t.StartTimestampUtc) : filtered.OrderBy(t => t.StartTimestampUtc)
            };

            var list = ordered.ToList();
            var pageItems = list.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            await WriteJsonAsync(context, new PagedQueryResult<TraceSnapshot>
            {
                Items = pageItems,
                TotalCount = list.Count,
                Page = page,
                PageSize = pageSize
            }).ConfigureAwait(false);
            return;
        }

        var queryOptions = new TraceQueryOptions
        {
            Query = query,
            Category = category,
            Endpoint = endpoint,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            ServiceName = service,
            Environment = env,
            InstanceId = instance,
            Page = page,
            PageSize = pageSize,
            OnlySlow = onlySlow,
            OnlyErrors = onlyErrors,
            SlowThresholdMs = _runtimeOptions.Filters.SlowRequestThresholdMs,
            SortBy = string.IsNullOrWhiteSpace(sortBy) ? "Date" : sortBy,
            SortDescending = sortDesc
        };

        var pagedResult = await _store.QueryTracesAsync(queryOptions, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, pagedResult).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleTraceByIdApiAsync(HttpContext context, string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var snapshot = await _store.GetTraceByIdAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (snapshot is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!DashboardAuthService.IsServiceAllowed(context.User, snapshot.ServiceName))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await WriteJsonAsync(context, new { error = "Access to this service's trace is not permitted for your account." }).ConfigureAwait(false);
            return;
        }

        var allowedServices = DashboardAuthService.GetAllowedServices(context.User);
        var rawSpans = await _store.GetTraceSpansAsync(snapshot.TraceId, context.RequestAborted).ConfigureAwait(false);
        var spans = FilterByAllowedServices(rawSpans, s => s.ServiceName, allowedServices);
        var logsPaged = await _store.QueryLogsAsync(new LogQueryOptions { TraceId = snapshot.TraceId, Page = 1, PageSize = 100 }, context.RequestAborted).ConfigureAwait(false);
        var correlatedLogs = FilterByAllowedServices(logsPaged.Items, l => l.ServiceName, allowedServices);

        var detailPayload = new
        {
            traceId = snapshot.TraceId,
            spanId = snapshot.SpanId,
            parentSpanId = snapshot.ParentSpanId,
            operationName = snapshot.OperationName,
            category = snapshot.Category,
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
            callTree = snapshot.CallTree,
            tags = snapshot.Tags,
            metrics = snapshot.Metrics,
            logs = snapshot.Logs,
            baggage = snapshot.Baggage,
            spans,
            correlatedLogs
        };

        await WriteJsonAsync(context, detailPayload).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleLogsApiAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return;
        var (fromUtc, toUtc, service, env, instance, allowedServices) = (scoped.FromUtc, scoped.ToUtc, scoped.Service, scoped.Env, scoped.Instance, scoped.AllowedServices);
        var q = context.Request.Query;

        LogSeverity? exactSev = Enum.TryParse<LogSeverity>(q["severity"].ToString(), true, out var sVal) ? sVal : null;
        LogSeverity? minSev = Enum.TryParse<LogSeverity>(q["minSeverity"].ToString(), true, out var msVal) ? msVal : null;
        var page = int.TryParse(q["page"], out var pg) ? Math.Max(1, pg) : 1;
        var pageSize = int.TryParse(q["pageSize"], out var ps) ? Math.Clamp(ps, 1, 200) : 50;

        if (allowedServices is { Count: 0 })
        {
            await WriteJsonAsync(context, new PagedQueryResult<LogRecord> { Items = Array.Empty<LogRecord>(), TotalCount = 0, Page = page, PageSize = pageSize }).ConfigureAwait(false);
            return;
        }

        var opts = new LogQueryOptions
        {
            Query = q["query"].ToString(),
            Severity = exactSev,
            MinSeverity = minSev,
            Category = q["category"].ToString(),
            TraceId = q["traceId"].ToString(),
            CorrelationId = q["correlationId"].ToString(),
            Endpoint = q["endpoint"].ToString(),
            OnlyErrors = bool.TryParse(q["onlyErrors"], out var oe) && oe,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            ServiceName = service,
            Environment = env,
            InstanceId = instance,
            SortBy = string.IsNullOrWhiteSpace(q["sortBy"]) ? "Timestamp" : q["sortBy"].ToString(),
            SortDescending = !bool.TryParse(q["sortDesc"], out var sd) || sd,
            Page = allowedServices != null && string.IsNullOrEmpty(service) ? 1 : page,
            PageSize = allowedServices != null && string.IsNullOrEmpty(service) ? 1000 : pageSize
        };

        var result = await _store.QueryLogsAsync(opts, context.RequestAborted).ConfigureAwait(false);
        if (allowedServices != null && string.IsNullOrEmpty(service))
        {
            var scopedItems = FilterByAllowedServices(result.Items, l => l.ServiceName, allowedServices);
            var pageItems = scopedItems.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            result = new PagedQueryResult<LogRecord>
            {
                Items = pageItems,
                TotalCount = scopedItems.Count,
                Page = page,
                PageSize = pageSize
            };
        }

        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    private async Task HandleLogStreamSseAsync(HttpContext context)
    {
        var allowedServices = DashboardAuthService.GetAllowedServices(context.User);
        context.Response.Headers["Cache-Control"] = "no-cache";
        context.Response.Headers["Connection"] = "keep-alive";
        context.Response.ContentType = "text/event-stream; charset=utf-8";

        var ct = context.RequestAborted;
        if (_engine is not RuntimeLensEngine coreEngine)
        {
            await context.Response.WriteAsync(": live stream unavailable\n\n", ct).ConfigureAwait(false);
            return;
        }

        var sseChannel = Channel.CreateBounded<LogRecord>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        using var sub = coreEngine.SubscribeToLogs(rec =>
        {
            if (allowedServices != null && (string.IsNullOrWhiteSpace(rec.ServiceName) || !allowedServices.Contains(rec.ServiceName)))
                return;
            sseChannel.Writer.TryWrite(rec);
        });
        await context.Response.WriteAsync(": connected\n\n", ct).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(ct).ConfigureAwait(false);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeatCts.CancelAfter(TimeSpan.FromSeconds(15));

                try
                {
                    if (await sseChannel.Reader.WaitToReadAsync(heartbeatCts.Token).ConfigureAwait(false))
                    {
                        while (sseChannel.Reader.TryRead(out var rec))
                        {
                            var json = JsonSerializer.Serialize(rec, RuntimeLensJsonContext.Default.LogRecord);
                            await context.Response.WriteAsync($"data: {json}\n\n", ct).ConfigureAwait(false);
                        }
                        await context.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await context.Response.WriteAsync(": keepalive\n\n", ct).ConfigureAwait(false);
                    await context.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal client disconnect
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleApmEndpointsApiAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return;
        var (fromUtc, toUtc, service, env, instance, allowedServices) = (scoped.FromUtc, scoped.ToUtc, scoped.Service, scoped.Env, scoped.Instance, scoped.AllowedServices);
        var rawTraces = allowedServices is { Count: 0 }
            ? (IReadOnlyList<TraceSnapshot>)Array.Empty<TraceSnapshot>()
            : await _store.GetTracesInRangeAsync(fromUtc, toUtc, service, env, instance, 5000, context.RequestAborted).ConfigureAwait(false);
        var traces = FilterByAllowedServices(rawTraces, t => t.ServiceName, allowedServices);
        var httpRoots = traces.Where(t => string.IsNullOrEmpty(t.ParentSpanId) && (t.HttpDetails == null || !t.HttpDetails.IsOutgoing)).ToList();
        if (httpRoots.Count == 0) httpRoots = traces.Where(t => string.IsNullOrEmpty(t.ParentSpanId)).ToList();

        var windowSeconds = httpRoots.Count > 1
            ? Math.Max(1.0, ((toUtc ?? DateTime.UtcNow) - (fromUtc ?? httpRoots.Min(t => t.StartTimestampUtc))).TotalSeconds)
            : 1.0;

        int c2xx = 0, c3xx = 0, c4xx = 0, c5xx = 0;
        foreach (var t in httpRoots)
        {
            var code = t.HttpStatusCode ?? t.HttpDetails?.StatusCode ?? (t.Exception != null ? 500 : 200);
            if (code >= 200 && code < 300) c2xx++;
            else if (code >= 300 && code < 400) c3xx++;
            else if (code >= 400 && code < 500) c4xx++;
            else if (code >= 500) c5xx++;
        }

        var endpoints = httpRoots
            .GroupBy(t => string.IsNullOrEmpty(t.Endpoint) ? t.OperationName : t.Endpoint, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var durs = g.Select(x => x.DurationMs).OrderBy(d => d).ToArray();
                var errCount = g.Count(IsErrorTrace);
                var slowCount = g.Count(x => x.DurationMs >= _runtimeOptions.Filters.SlowRequestThresholdMs);
                return new
                {
                    endpoint = g.First().Endpoint is { Length: > 0 } ep ? ep : g.First().OperationName,
                    category = g.First().Category,
                    count = g.Count(),
                    rps = Math.Round(g.Count() / windowSeconds, 2),
                    errorCount = errCount,
                    errorRatePercent = Math.Round((double)errCount / g.Count() * 100.0, 2),
                    slowCount,
                    avgLatencyMs = Math.Round(durs.Average(), 2),
                    p50LatencyMs = ComputePercentile(durs, 50),
                    p95LatencyMs = ComputePercentile(durs, 95),
                    p99LatencyMs = ComputePercentile(durs, 99),
                    maxLatencyMs = Math.Round(durs[^1], 2),
                    avgMemoryBytes = (long)g.Average(x => x.MemoryAllocatedBytes)
                };
            })
            .OrderByDescending(e => e.avgLatencyMs)
            .ToList();

        await WriteJsonAsync(context, new
        {
            totalRequests = httpRoots.Count,
            statusDistribution = new { s2xx = c2xx, s3xx = c3xx, s4xx = c4xx, s5xx = c5xx },
            endpoints
        }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleDependenciesApiAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return;
        var (fromUtc, toUtc, service, env, instance, allowedServices) = (scoped.FromUtc, scoped.ToUtc, scoped.Service, scoped.Env, scoped.Instance, scoped.AllowedServices);
        var rawTraces = allowedServices is { Count: 0 }
            ? (IReadOnlyList<TraceSnapshot>)Array.Empty<TraceSnapshot>()
            : await _store.GetTracesInRangeAsync(fromUtc, toUtc, service, env, instance, 5000, context.RequestAborted).ConfigureAwait(false);
        var traces = FilterByAllowedServices(rawTraces, t => t.ServiceName, allowedServices);

        var sqlSpans = traces.Where(t => t.SqlDetails != null || t.Category.Equals("SQL", StringComparison.OrdinalIgnoreCase) || t.Category.Equals("Database", StringComparison.OrdinalIgnoreCase)).ToList();
        var redisSpans = traces.Where(t => t.RedisDetails != null || t.Category.Equals("REDIS", StringComparison.OrdinalIgnoreCase)).ToList();
        var httpOutSpans = traces.Where(t => t.HttpDetails != null && t.HttpDetails.IsOutgoing).ToList();

        await WriteJsonAsync(context, new
        {
            database = new
            {
                count = sqlSpans.Count,
                errorCount = sqlSpans.Count(t => t.Exception != null || t.SqlDetails?.IsSuccess == false),
                slowCount = sqlSpans.Count(t => t.DurationMs >= _runtimeOptions.Alerting.SlowSqlThresholdMs),
                avgDurationMs = sqlSpans.Count > 0 ? Math.Round(sqlSpans.Average(t => t.DurationMs), 2) : 0.0,
                items = sqlSpans.Take(100).Select(t => new
                {
                    traceId = t.TraceId,
                    spanId = t.SpanId,
                    operationName = t.OperationName,
                    commandText = t.SqlDetails?.CommandText ?? t.Tags.FirstOrDefault(x => x.Key == "db.statement").Value ?? t.OperationName,
                    database = t.SqlDetails?.Database ?? t.Tags.FirstOrDefault(x => x.Key == "db.name").Value ?? string.Empty,
                    provider = t.SqlDetails?.Provider ?? string.Empty,
                    isTransaction = t.SqlDetails?.IsTransaction ?? false,
                    durationMs = Math.Round(t.DurationMs, 2),
                    isSuccess = t.Exception is null && (t.SqlDetails?.IsSuccess ?? true),
                    errorMessage = t.Exception?.Message ?? t.SqlDetails?.ErrorMessage ?? string.Empty,
                    timestampUtc = t.StartTimestampUtc
                })
            },
            redis = new
            {
                count = redisSpans.Count,
                errorCount = redisSpans.Count(t => t.Exception != null || t.RedisDetails?.IsSuccess == false),
                slowCount = redisSpans.Count(t => t.DurationMs >= _runtimeOptions.Alerting.SlowRedisThresholdMs),
                avgDurationMs = redisSpans.Count > 0 ? Math.Round(redisSpans.Average(t => t.DurationMs), 2) : 0.0,
                items = redisSpans.Take(100).Select(t => new
                {
                    traceId = t.TraceId,
                    spanId = t.SpanId,
                    command = t.RedisDetails?.Command ?? t.OperationName,
                    key = t.RedisDetails?.Key ?? string.Empty,
                    endpoint = t.RedisDetails?.Endpoint ?? string.Empty,
                    durationMs = Math.Round(t.DurationMs, 2),
                    isSuccess = t.Exception is null && (t.RedisDetails?.IsSuccess ?? true),
                    isTimeout = t.RedisDetails?.IsTimeout ?? false,
                    errorMessage = t.Exception?.Message ?? t.RedisDetails?.ErrorMessage ?? string.Empty,
                    timestampUtc = t.StartTimestampUtc
                })
            },
            outgoingHttp = new
            {
                count = httpOutSpans.Count,
                errorCount = httpOutSpans.Count(t => t.Exception != null || (t.HttpDetails?.StatusCode ?? 200) >= 500 || t.HttpDetails?.IsTimeout == true),
                avgDurationMs = httpOutSpans.Count > 0 ? Math.Round(httpOutSpans.Average(t => t.DurationMs), 2) : 0.0,
                items = httpOutSpans.Take(100).Select(t => new
                {
                    traceId = t.TraceId,
                    spanId = t.SpanId,
                    method = t.HttpDetails?.Method ?? "GET",
                    host = t.HttpDetails?.Host ?? string.Empty,
                    url = t.HttpDetails?.Url ?? t.OperationName,
                    statusCode = t.HttpDetails?.StatusCode ?? 0,
                    durationMs = Math.Round(t.DurationMs, 2),
                    isTimeout = t.HttpDetails?.IsTimeout ?? false,
                    errorMessage = t.Exception?.Message ?? t.HttpDetails?.ErrorMessage ?? string.Empty,
                    timestampUtc = t.StartTimestampUtc
                })
            }
        }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleMetricsApiAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return;
        var (fromUtc, toUtc, service, env, instance, allowedServices) = (scoped.FromUtc, scoped.ToUtc, scoped.Service, scoped.Env, scoped.Instance, scoped.AllowedServices);
        var metricName = context.Request.Query["name"].ToString();
        var names = await _store.GetMetricNamesAsync(context.RequestAborted).ConfigureAwait(false);
        var latestRegistry = FilterByAllowedServices(_engine.Metrics.GetLatestSnapshots(), m => m.ServiceName, allowedServices);

        var allNames = names.Union(latestRegistry.Select(m => m.Name), StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var selected = !string.IsNullOrWhiteSpace(metricName) ? metricName : allNames.FirstOrDefault() ?? string.Empty;
        IReadOnlyList<MetricPoint> series = Array.Empty<MetricPoint>();
        if (!string.IsNullOrWhiteSpace(selected) && allowedServices is not { Count: 0 })
        {
            var rawSeries = await _store.QueryMetricsAsync(new MetricQueryOptions
            {
                Name = selected,
                FromUtc = fromUtc,
                ToUtc = toUtc,
                ServiceName = service,
                Environment = env,
                InstanceId = instance,
                Limit = 300
            }, context.RequestAborted).ConfigureAwait(false);
            series = FilterByAllowedServices(rawSeries, p => p.ServiceName, allowedServices);
        }

        await WriteJsonAsync(context, new
        {
            names = allNames,
            selected,
            latest = latestRegistry,
            series
        }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleRuntimeApiAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return;
        var (fromUtc, toUtc, service, env, instance, allowedServices) = (scoped.FromUtc, scoped.ToUtc, scoped.Service, scoped.Env, scoped.Instance, scoped.AllowedServices);
        var rawHistory = allowedServices is { Count: 0 }
            ? (IReadOnlyList<RuntimeMetricsSnapshot>)Array.Empty<RuntimeMetricsSnapshot>()
            : await _store.GetRuntimeSnapshotsAsync(fromUtc, toUtc, service, env, instance, 240, context.RequestAborted).ConfigureAwait(false);
        var history = FilterByAllowedServices(rawHistory, h => h.ServiceName, allowedServices);
        var hostAllowed = allowedServices is null || allowedServices.Contains(_runtimeOptions.ServiceName ?? string.Empty);
        var live = (hostAllowed ? _runtimeCollector?.Collect() : null) ?? history.LastOrDefault() ?? new RuntimeMetricsSnapshot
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

        await WriteJsonAsync(context, new { live, history }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleExceptionsApiAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return;
        var (fromUtc, toUtc, service, env, instance, allowedServices) = (scoped.FromUtc, scoped.ToUtc, scoped.Service, scoped.Env, scoped.Instance, scoped.AllowedServices);
        var rawTraces = allowedServices is { Count: 0 }
            ? (IReadOnlyList<TraceSnapshot>)Array.Empty<TraceSnapshot>()
            : await _store.GetTracesInRangeAsync(fromUtc, toUtc, service, env, instance, 5000, context.RequestAborted).ConfigureAwait(false);
        var traces = FilterByAllowedServices(rawTraces, t => t.ServiceName, allowedServices);
        var errorTraces = traces.Where(t => t.Exception != null).ToList();

        var groups = errorTraces
            .GroupBy(t => t.Exception!.Type, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                exceptionType = g.First().Exception!.Type,
                count = g.Count(),
                lastSeenUtc = g.Max(x => x.StartTimestampUtc),
                latestMessage = g.OrderByDescending(x => x.StartTimestampUtc).First().Exception!.Message,
                affectedEndpoints = g.Select(x => string.IsNullOrEmpty(x.Endpoint) ? x.OperationName : x.Endpoint).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToList(),
                latestTraceId = g.OrderByDescending(x => x.StartTimestampUtc).First().TraceId
            })
            .OrderByDescending(x => x.count)
            .ToList();

        var occurrences = errorTraces
            .OrderByDescending(t => t.StartTimestampUtc)
            .Take(100)
            .Select(t => new
            {
                traceId = t.TraceId,
                spanId = t.SpanId,
                operationName = t.OperationName,
                endpoint = t.Endpoint,
                type = t.Exception!.Type,
                message = t.Exception.Message,
                stackTrace = t.Exception.StackTrace,
                timestampUtc = t.StartTimestampUtc
            })
            .ToList();

        await WriteJsonAsync(context, new { totalExceptions = errorTraces.Count, groups, occurrences }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleAlertsApiAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return;
        var allowedServices = scoped.AllowedServices;
        var selectedService = scoped.Service;
        var includeHistory = bool.TryParse(context.Request.Query["includeHistory"], out var ih) && ih;

        var activeAlerts = FilterByAllowedServices(_analysis.GetActiveAlerts(), a => a.ServiceName, allowedServices);
        if (!string.IsNullOrWhiteSpace(selectedService))
        {
            activeAlerts = activeAlerts.Where(a => string.Equals(a.ServiceName, selectedService, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (!includeHistory)
        {
            var alertDtos = activeAlerts.Select(MapAlertDto);
            await WriteJsonAsync(context, alertDtos).ConfigureAwait(false);
            return;
        }

        var history = FilterByAllowedServices(_analysis.GetAlertHistory(new AlertQueryOptions { Limit = 200 }), a => a.ServiceName, allowedServices);
        if (!string.IsNullOrWhiteSpace(selectedService))
        {
            history = history.Where(a => string.Equals(a.ServiceName, selectedService, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        var rules = _analysis.GetRuleDefinitions();
        await WriteJsonAsync(context, new
        {
            active = activeAlerts.Select(MapAlertDto),
            history = history.Select(MapAlertDto),
            rules
        }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleAlertRulesApiAsync(HttpContext context)
    {
        await WriteJsonAsync(context, _analysis.GetRuleDefinitions()).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleAcknowledgeAlertApiAsync(HttpContext context, string alertId)
    {
        var allowedServices = DashboardAuthService.GetAllowedServices(context.User);
        if (allowedServices != null)
        {
            var matching = _analysis.GetActiveAlerts().FirstOrDefault(a => string.Equals(a.Id, alertId, StringComparison.OrdinalIgnoreCase));
            if (matching != null && !allowedServices.Contains(matching.ServiceName ?? string.Empty))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await WriteJsonAsync(context, new { error = "Access to this service's alert is not permitted for your account." }).ConfigureAwait(false);
                return;
            }
        }

        var actor = context.User?.Identity?.Name ?? "dashboard";
        var acked = _analysis.AcknowledgeAlert(alertId, actor);
        await _store.UpdateAlertStateAsync(alertId, AlertState.Acknowledged, actor, context.RequestAborted).ConfigureAwait(false);
        if (!acked)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { acknowledged = false }).ConfigureAwait(false);
            return;
        }

        await _authService.RecordAuditAsync(context, "AlertAcknowledged", alertId, "Acknowledged alert").ConfigureAwait(false);
        await WriteJsonAsync(context, new { acknowledged = true, alertId }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleClearAlertsApiAsync(HttpContext context)
    {
        _analysis.ClearAlerts();
        await _authService.RecordAuditAsync(context, "AlertsCleared", "alerts", "Cleared active alerts").ConfigureAwait(false);
        await WriteJsonAsync(context, new { cleared = true }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleGetNotificationSettingsApiAsync(HttpContext context)
    {
        var settings = await _notificationDispatcher.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false);
        ApplyDefensiveHeaders(context, isAsset: false);
        await WriteJsonAsync(context, BuildNotificationBundlePayload(settings)).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleSaveNotificationSettingsApiAsync(HttpContext context)
    {
        AlertNotificationSettings? incoming;
        try
        {
            incoming = await JsonSerializer.DeserializeAsync<AlertNotificationSettings>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid notification configuration JSON payload." }).ConfigureAwait(false);
            return;
        }

        if (incoming is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Notification configuration payload is required." }).ConfigureAwait(false);
            return;
        }

        try
        {
            var saved = await _notificationDispatcher.SaveSettingsAsync(incoming, preserveBlankSecrets: true, context.RequestAborted).ConfigureAwait(false);
            var enabledNames = saved.Channels.Where(c => c.Enabled).Select(c => $"{c.Name} ({c.Type})").ToList();

            await _authService.RecordAuditAsync(
                context,
                "NotificationConfigUpdated",
                "alerts/notifications",
                enabledNames.Count > 0 ? $"Enabled: {string.Join(", ", enabledNames)}" : "All notification channels disabled").ConfigureAwait(false);

            await WriteJsonAsync(context, BuildNotificationBundlePayload(saved)).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = ex.Message }).ConfigureAwait(false);
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleUpdateNotificationGlobalSettingsApiAsync(HttpContext context)
    {
        NotificationCooldownRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<NotificationCooldownRequest>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid cooldown settings JSON payload." }).ConfigureAwait(false);
            return;
        }

        if (req is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Cooldown settings payload is required." }).ConfigureAwait(false);
            return;
        }

        var saved = await _notificationDispatcher.UpdateGlobalCooldownAsync(req.DefaultCooldownMinutes, context.RequestAborted).ConfigureAwait(false);
        await _authService.RecordAuditAsync(
            context,
            "NotificationConfigUpdated",
            "alerts/notifications/settings",
            $"DefaultCooldownMinutes={saved.DefaultCooldownMinutes}").ConfigureAwait(false);

        await WriteJsonAsync(context, BuildNotificationBundlePayload(saved)).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleUpsertNotificationChannelApiAsync(HttpContext context, string? routeChannelId)
    {
        AlertNotificationChannel? incoming;
        try
        {
            incoming = await JsonSerializer.DeserializeAsync<AlertNotificationChannel>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid notification channel JSON payload." }).ConfigureAwait(false);
            return;
        }

        if (incoming is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Notification channel payload is required." }).ConfigureAwait(false);
            return;
        }

        var isUpdate = !string.IsNullOrWhiteSpace(routeChannelId);
        if (isUpdate)
        {
            incoming.Id = routeChannelId!.Trim();
        }
        else if (string.IsNullOrWhiteSpace(incoming.Id))
        {
            incoming.Id = "ch_" + Guid.NewGuid().ToString("N").Substring(0, 12);
        }

        try
        {
            var savedChannel = await _notificationDispatcher.UpsertChannelAsync(incoming, preserveBlankSecrets: true, context.RequestAborted).ConfigureAwait(false);
            var settings = await _notificationDispatcher.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false);

            await _authService.RecordAuditAsync(
                context,
                isUpdate ? "NotificationChannelUpdated" : "NotificationChannelCreated",
                savedChannel.Name,
                $"Type={savedChannel.Type}, Enabled={savedChannel.Enabled}, MinSeverity={savedChannel.MinimumSeverity}, Cooldown={(savedChannel.CooldownMinutes.HasValue ? savedChannel.CooldownMinutes.Value + "m" : "default")}").ConfigureAwait(false);

            if (!isUpdate)
            {
                context.Response.StatusCode = StatusCodes.Status201Created;
            }

            await WriteJsonAsync(context, new
            {
                channel = MapSanitizedNotificationChannel(savedChannel),
                defaultCooldownMinutes = settings.DefaultCooldownMinutes,
                channels = settings.Channels.Select(MapSanitizedNotificationChannel).ToList(),
                settings = MapSanitizedNotificationSettings(settings),
                recentDeliveries = _notificationDispatcher.GetRecentDeliveries(30)
            }).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = ex.Message }).ConfigureAwait(false);
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleDeleteNotificationChannelApiAsync(HttpContext context, string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Channel ID is required." }).ConfigureAwait(false);
            return;
        }

        var existing = (await _notificationDispatcher.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false))
            .Channels.FirstOrDefault(c => string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));

        var deleted = await _notificationDispatcher.DeleteChannelAsync(channelId, context.RequestAborted).ConfigureAwait(false);
        if (!deleted)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { deleted = false, error = "Notification channel not found." }).ConfigureAwait(false);
            return;
        }

        await _authService.RecordAuditAsync(
            context,
            "NotificationChannelDeleted",
            existing?.Name ?? channelId,
            existing != null ? $"Deleted {existing.Type} channel" : "Deleted notification channel").ConfigureAwait(false);

        var settings = await _notificationDispatcher.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, new
        {
            deleted = true,
            id = channelId,
            defaultCooldownMinutes = settings.DefaultCooldownMinutes,
            channels = settings.Channels.Select(MapSanitizedNotificationChannel).ToList(),
            settings = MapSanitizedNotificationSettings(settings),
            recentDeliveries = _notificationDispatcher.GetRecentDeliveries(30)
        }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleTestNotificationApiAsync(HttpContext context)
    {
        NotificationTestRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<NotificationTestRequest>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid test notification request payload." }).ConfigureAwait(false);
            return;
        }

        if (req is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Test notification request payload is required." }).ConfigureAwait(false);
            return;
        }

        try
        {
            NotificationDeliveryRecord result;
            if (!string.IsNullOrWhiteSpace(req.ChannelId) || req.ChannelConfig != null)
            {
                result = await _notificationDispatcher.SendTestChannelAsync(req.ChannelId, req.ChannelConfig, context.RequestAborted).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(req.Channel))
            {
                result = await _notificationDispatcher.SendTestAsync(req.Channel, req.Settings, context.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = "Specify either channelId, channelConfig, or channel ('email', 'webhook', 'telegram')." }).ConfigureAwait(false);
                return;
            }

            await _authService.RecordAuditAsync(
                context,
                "NotificationTestSent",
                string.IsNullOrWhiteSpace(result.ChannelName) ? result.Channel : $"{result.ChannelName} ({result.Channel})",
                result.Success ? $"Delivered in {result.DurationMs} ms" : result.ErrorMessage,
                success: result.Success).ConfigureAwait(false);

            await WriteJsonAsync(context, new
            {
                result,
                recentDeliveries = _notificationDispatcher.GetRecentDeliveries(30)
            }).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = ex.Message }).ConfigureAwait(false);
        }
    }

    private object BuildNotificationBundlePayload(AlertNotificationSettings settings) => new
    {
        defaultCooldownMinutes = settings.DefaultCooldownMinutes,
        updatedAtUtc = settings.UpdatedAtUtc,
        channels = settings.Channels.Select(MapSanitizedNotificationChannel).ToList(),
        settings = MapSanitizedNotificationSettings(settings),
        recentDeliveries = _notificationDispatcher.GetRecentDeliveries(30)
    };

    private static object MapSanitizedNotificationChannel(AlertNotificationChannel ch)
    {
        string targetSummary = ch.Type switch
        {
            NotificationChannelType.Email => ch.Email != null
                ? (!string.IsNullOrWhiteSpace(ch.Email.Recipients) ? ch.Email.Recipients : ch.Email.Host)
                : string.Empty,
            NotificationChannelType.Webhook => ch.Webhook?.Url ?? string.Empty,
            NotificationChannelType.Telegram => ch.Telegram?.ChatId ?? string.Empty,
            _ => string.Empty
        };

        return new
        {
            id = ch.Id,
            name = ch.Name,
            type = ch.Type.ToString(),
            enabled = ch.Enabled,
            minimumSeverity = ch.MinimumSeverity.ToString(),
            cooldownMinutes = ch.CooldownMinutes,
            serviceFilter = ch.ServiceFilter ?? new List<string>(),
            targetSummary,
            createdAtUtc = ch.CreatedAtUtc,
            updatedAtUtc = ch.UpdatedAtUtc,
            email = ch.Email is null ? null : new
            {
                enabled = ch.Enabled,
                host = ch.Email.Host,
                port = ch.Email.Port,
                useSsl = ch.Email.UseSsl,
                username = ch.Email.Username,
                password = string.Empty,
                hasPassword = !string.IsNullOrEmpty(ch.Email.Password),
                fromAddress = ch.Email.FromAddress,
                fromName = ch.Email.FromName,
                recipients = ch.Email.Recipients,
                subjectPrefix = ch.Email.SubjectPrefix,
                dashboardBaseUrl = ch.Email.DashboardBaseUrl,
                minimumSeverity = ch.MinimumSeverity.ToString()
            },
            webhook = ch.Webhook is null ? null : new
            {
                enabled = ch.Enabled,
                url = ch.Webhook.Url,
                httpMethod = ch.Webhook.HttpMethod,
                authType = ch.Webhook.AuthType,
                authHeaderName = ch.Webhook.AuthHeaderName,
                authToken = string.Empty,
                hasAuthToken = !string.IsNullOrEmpty(ch.Webhook.AuthToken),
                customHeaders = ch.Webhook.CustomHeaders,
                customPayloadTemplate = ch.Webhook.CustomPayloadTemplate,
                timeoutSeconds = ch.Webhook.TimeoutSeconds,
                minimumSeverity = ch.MinimumSeverity.ToString()
            },
            telegram = ch.Telegram is null ? null : new
            {
                enabled = ch.Enabled,
                botToken = string.Empty,
                hasBotToken = !string.IsNullOrEmpty(ch.Telegram.BotToken),
                chatId = ch.Telegram.ChatId,
                messageThreadId = ch.Telegram.MessageThreadId,
                disableNotification = ch.Telegram.DisableNotification,
                dashboardBaseUrl = ch.Telegram.DashboardBaseUrl,
                minimumSeverity = ch.MinimumSeverity.ToString()
            }
        };
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandlePreviewEmailTemplateApiAsync(HttpContext context)
    {
        EmailNotificationSettings? candidate = null;
        if (context.Request.ContentLength is > 0)
        {
            try
            {
                candidate = await JsonSerializer.DeserializeAsync<EmailNotificationSettings>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                candidate = null;
            }
        }

        var saved = await _notificationDispatcher.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false);
        var effective = candidate ?? saved.Email;
        var sample = _notificationDispatcher.CreateSampleTestAlert();
        var subject = AlertEmailTemplateBuilder.BuildSubject(sample, effective, isTest: false);
        var html = AlertEmailTemplateBuilder.BuildHtml(sample, effective, isTest: false);

        await WriteJsonAsync(context, new { subject, html }).ConfigureAwait(false);
    }

    private static object MapSanitizedNotificationSettings(AlertNotificationSettings settings) => new
    {
        updatedAtUtc = settings.UpdatedAtUtc,
        email = new
        {
            enabled = settings.Email.Enabled,
            host = settings.Email.Host,
            port = settings.Email.Port,
            useSsl = settings.Email.UseSsl,
            username = settings.Email.Username,
            password = string.Empty,
            hasPassword = !string.IsNullOrEmpty(settings.Email.Password),
            fromAddress = settings.Email.FromAddress,
            fromName = settings.Email.FromName,
            recipients = settings.Email.Recipients,
            subjectPrefix = settings.Email.SubjectPrefix,
            dashboardBaseUrl = settings.Email.DashboardBaseUrl,
            minimumSeverity = settings.Email.MinimumSeverity.ToString()
        },
        webhook = new
        {
            enabled = settings.Webhook.Enabled,
            url = settings.Webhook.Url,
            httpMethod = settings.Webhook.HttpMethod,
            authType = settings.Webhook.AuthType,
            authHeaderName = settings.Webhook.AuthHeaderName,
            authToken = string.Empty,
            hasAuthToken = !string.IsNullOrEmpty(settings.Webhook.AuthToken),
            customHeaders = settings.Webhook.CustomHeaders,
            customPayloadTemplate = settings.Webhook.CustomPayloadTemplate,
            timeoutSeconds = settings.Webhook.TimeoutSeconds,
            minimumSeverity = settings.Webhook.MinimumSeverity.ToString()
        },
        telegram = new
        {
            enabled = settings.Telegram.Enabled,
            botToken = string.Empty,
            hasBotToken = !string.IsNullOrEmpty(settings.Telegram.BotToken),
            chatId = settings.Telegram.ChatId,
            messageThreadId = settings.Telegram.MessageThreadId,
            disableNotification = settings.Telegram.DisableNotification,
            dashboardBaseUrl = settings.Telegram.DashboardBaseUrl,
            minimumSeverity = settings.Telegram.MinimumSeverity.ToString()
        }
    };

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleClearAllApiAsync(HttpContext context)
    {
        await _store.ClearAsync(context.RequestAborted).ConfigureAwait(false);
        _analysis.ClearAlerts();
        await _authService.RecordAuditAsync(context, "TelemetryCleared", "telemetry", "Cleared captured traces, logs, metrics, and alerts").ConfigureAwait(false);
        await WriteJsonAsync(context, new { cleared = true }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleGetDashboardsApiAsync(HttpContext context)
    {
        var dashboards = await _store.GetDashboardsAsync(context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, dashboards).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleGetDashboardByIdApiAsync(HttpContext context, string id)
    {
        var dash = await _store.GetDashboardByIdAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (dash is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        await WriteJsonAsync(context, dash).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleSaveDashboardApiAsync(HttpContext context, string? routeId)
    {
        DashboardDefinition? dashboard;
        try
        {
            dashboard = await JsonSerializer.DeserializeAsync<DashboardDefinition>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid dashboard JSON payload." }).ConfigureAwait(false);
            return;
        }

        if (dashboard is null || string.IsNullOrWhiteSpace(dashboard.Name))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Dashboard name is required." }).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(routeId)) dashboard.Id = routeId!;
        if (string.IsNullOrWhiteSpace(dashboard.Id)) dashboard.Id = Guid.NewGuid().ToString("N");
        if (dashboard.SchemaVersion <= 0) dashboard.SchemaVersion = 1;
        if (dashboard.Widgets.Count > 50)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "A dashboard can contain at most 50 widgets." }).ConfigureAwait(false);
            return;
        }

        foreach (var w in dashboard.Widgets)
        {
            if (string.IsNullOrWhiteSpace(w.Id)) w.Id = Guid.NewGuid().ToString("N");
            w.W = Math.Max(2, Math.Min(12, w.W));
            w.H = Math.Max(1, Math.Min(6, w.H));
            w.Limit = Math.Max(1, Math.Min(100, w.Limit <= 0 ? 10 : w.Limit));
        }

        // Preserve server-managed public sharing metadata so layout saves never overwrite or forge share tokens
        var existing = await _store.GetDashboardByIdAsync(dashboard.Id, context.RequestAborted).ConfigureAwait(false);
        if (existing != null)
        {
            dashboard.IsPublic = existing.IsPublic;
            dashboard.PublicToken = existing.PublicToken;
            dashboard.PublicExpiresAtUtc = existing.PublicExpiresAtUtc;
            dashboard.PublicMaxTimeRange = existing.PublicMaxTimeRange;
            dashboard.PublicAllowTimeRangeSelection = existing.PublicAllowTimeRangeSelection;
            dashboard.CreatedAtUtc = existing.CreatedAtUtc;
        }
        else
        {
            dashboard.IsPublic = false;
            dashboard.PublicToken = null;
            dashboard.PublicExpiresAtUtc = null;
        }

        await _store.SaveDashboardAsync(dashboard, context.RequestAborted).ConfigureAwait(false);
        InvalidatePublicDashboardCache(dashboard.Id);
        await _authService.RecordAuditAsync(
            context,
            existing is null ? "DashboardCreated" : "DashboardUpdated",
            dashboard.Name,
            $"Dashboard ID: {dashboard.Id}, widgets: {dashboard.Widgets.Count}").ConfigureAwait(false);
        await WriteJsonAsync(context, dashboard).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleConfigureDashboardShareAsync(HttpContext context, string dashboardId)
    {
        if (!_options.PublicDashboards.Enabled)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await WriteJsonAsync(context, new { error = "Public dashboard sharing is disabled by server configuration." }).ConfigureAwait(false);
            return;
        }

        var dash = await _store.GetDashboardByIdAsync(dashboardId, context.RequestAborted).ConfigureAwait(false);
        if (dash is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "Dashboard not found." }).ConfigureAwait(false);
            return;
        }

        DashboardShareRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<DashboardShareRequest>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid share configuration JSON." }).ConfigureAwait(false);
            return;
        }

        req ??= new DashboardShareRequest();

        if (!req.Enabled)
        {
            dash.IsPublic = false;
            dash.PublicToken = null;
            dash.PublicExpiresAtUtc = null;
        }
        else
        {
            dash.IsPublic = true;
            if (req.RotateToken || string.IsNullOrWhiteSpace(dash.PublicToken) || !PublicTokenPattern.IsMatch(dash.PublicToken))
            {
                dash.PublicToken = GeneratePublicToken();
            }

            if (req.ExpiresInHours.HasValue && req.ExpiresInHours.Value > 0)
            {
                var safeHours = Math.Min(req.ExpiresInHours.Value, 24 * 365);
                dash.PublicExpiresAtUtc = DateTime.UtcNow.AddHours(safeHours);
            }
            else if (req.ExpiresInHours.HasValue && req.ExpiresInHours.Value <= 0)
            {
                dash.PublicExpiresAtUtc = null;
            }

            dash.PublicMaxTimeRange = ClampPublicRangeCode(req.MaxTimeRange ?? dash.PublicMaxTimeRange, _options.PublicDashboards.MaxAllowedTimeRange);
            if (req.AllowTimeRangeSelection.HasValue)
            {
                dash.PublicAllowTimeRangeSelection = req.AllowTimeRangeSelection.Value;
            }
        }

        await _store.SaveDashboardAsync(dash, context.RequestAborted).ConfigureAwait(false);
        InvalidatePublicDashboardCache(dash.Id);
        await _authService.RecordAuditAsync(
            context,
            "PublicShareUpdated",
            dash.Name,
            dash.IsPublic ? $"Public sharing enabled (maxRange={dash.PublicMaxTimeRange})" : "Public sharing disabled").ConfigureAwait(false);

        var routePrefix = (_options.RoutePrefix ?? "/runtimelens").TrimEnd('/');
        var hiddenSensitive = dash.Widgets.Count(w => !IsPublicSafeDataSource(w.DataSource));

        await WriteJsonAsync(context, new
        {
            id = dash.Id,
            isPublic = dash.IsPublic,
            publicToken = dash.PublicToken,
            publicPath = dash.IsPublic && !string.IsNullOrEmpty(dash.PublicToken) ? $"{routePrefix}/public/{dash.PublicToken}" : null,
            publicExpiresAtUtc = dash.PublicExpiresAtUtc,
            publicMaxTimeRange = dash.PublicMaxTimeRange,
            publicAllowTimeRangeSelection = dash.PublicAllowTimeRangeSelection,
            hiddenSensitiveWidgetCount = hiddenSensitive
        }).ConfigureAwait(false);
    }

    private async Task HandlePublicDashboardPageAsync(HttpContext context, string rawToken)
    {
        if (!_options.PublicDashboards.Enabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (!CheckPublicRateLimit(context)) return;

        var token = Uri.UnescapeDataString(rawToken ?? string.Empty).Trim();
        ApplyPublicSecurityHeaders(context);

        if (!PublicTokenPattern.IsMatch(token))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Public dashboard not found or expired.", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var dash = await FindActivePublicDashboardAsync(token, context.RequestAborted).ConfigureAwait(false);
        if (dash is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Public dashboard not found or expired.", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var publicHtml = RenderDashboardHtml(publicMode: true, publicToken: token, loginMode: false, currentUser: null);
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(publicHtml, context.RequestAborted).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Public Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Public Dashboard REST API response serialization.")]
    private async Task RoutePublicApiAsync(HttpContext context, string relativePath, string method)
    {
        if (!_options.PublicDashboards.Enabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!HttpMethods.IsGet(method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        ApplyPublicSecurityHeaders(context);
        if (!CheckPublicRateLimit(context)) return;

        const string prefix = "/api/public/dashboards/";
        if (!relativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var segments = relativePath.Substring(prefix.Length).Trim('/').Split('/');
        if (segments.Length == 0 || string.IsNullOrWhiteSpace(segments[0]))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var token = Uri.UnescapeDataString(segments[0]).Trim();
        if (!PublicTokenPattern.IsMatch(token))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "Dashboard not found or link expired." }).ConfigureAwait(false);
            return;
        }

        var dash = await FindActivePublicDashboardAsync(token, context.RequestAborted).ConfigureAwait(false);
        if (dash is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "Dashboard not found or link expired." }).ConfigureAwait(false);
            return;
        }

        var maxRange = ClampPublicRangeCode(dash.PublicMaxTimeRange, _options.PublicDashboards.MaxAllowedTimeRange);
        var allowedRanges = GetAllowedPublicRanges(maxRange);

        // GET /api/public/dashboards/{token}
        if (segments.Length == 1)
        {
            var safeWidgets = dash.Widgets
                .Where(w => IsPublicSafeDataSource(w.DataSource))
                .Select(w => new
                {
                    id = w.Id,
                    title = w.Title,
                    description = w.Description,
                    type = w.Type.ToString(),
                    w = w.W,
                    h = w.H,
                    warningThreshold = w.WarningThreshold,
                    criticalThreshold = w.CriticalThreshold
                })
                .ToList();

            await WriteJsonAsync(context, new
            {
                name = dash.Name,
                description = dash.Description,
                updatedAtUtc = dash.UpdatedAtUtc,
                expiresAtUtc = dash.PublicExpiresAtUtc,
                allowTimeRangeSelection = dash.PublicAllowTimeRangeSelection,
                maxTimeRange = maxRange,
                defaultRange = allowedRanges.Contains("15m") ? "15m" : allowedRanges[^1],
                allowedRanges,
                cacheSeconds = Math.Max(5, Math.Min(300, _options.PublicDashboards.CacheDurationSeconds)),
                widgets = safeWidgets
            }).ConfigureAwait(false);
            return;
        }

        // GET /api/public/dashboards/{token}/widgets/{widgetId}?range=15m
        if (segments.Length == 3 && segments[1].Equals("widgets", StringComparison.OrdinalIgnoreCase))
        {
            var widgetId = Uri.UnescapeDataString(segments[2]).Trim();
            var widget = dash.Widgets.FirstOrDefault(w => string.Equals(w.Id, widgetId, StringComparison.Ordinal));
            if (widget is null || !IsPublicSafeDataSource(widget.DataSource))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(context, new { error = "Widget not available." }).ConfigureAwait(false);
                return;
            }

            var requestedRange = context.Request.Query["range"].ToString().Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(requestedRange))
            {
                requestedRange = allowedRanges.Contains("15m") ? "15m" : allowedRanges[^1];
            }

            if (!dash.PublicAllowTimeRangeSelection && !requestedRange.Equals(allowedRanges.Contains("15m") ? "15m" : allowedRanges[^1], StringComparison.OrdinalIgnoreCase))
            {
                requestedRange = allowedRanges.Contains("15m") ? "15m" : allowedRanges[^1];
            }

            if (!allowedRanges.Contains(requestedRange))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = $"Time range '{requestedRange}' exceeds allowed public dashboard window ({maxRange})." }).ConfigureAwait(false);
                return;
            }

            var cacheKey = $"{dash.Id}|{widget.Id}|{requestedRange}";
            var nowUtc = DateTime.UtcNow;
            if (_publicWidgetCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > nowUtc)
            {
                await WriteJsonAsync(context, cached.Result).ConfigureAwait(false);
                return;
            }

            var (fromUtc, toUtc) = ResolveRelativeRangeUtc(requestedRange, nowUtc);
            var rawResult = await _widgetEngine.ExecuteAsync(new WidgetQueryRequest
            {
                DataSource = widget.DataSource,
                WidgetType = widget.Type,
                MetricName = widget.MetricName,
                Category = widget.Category,
                Limit = Math.Min(25, Math.Max(1, widget.Limit)),
                FromUtc = fromUtc,
                ToUtc = toUtc
            }, context.RequestAborted).ConfigureAwait(false);

            var sanitized = SanitizePublicWidgetResult(rawResult);
            var ttlSec = Math.Max(5, Math.Min(300, _options.PublicDashboards.CacheDurationSeconds));
            if (_publicWidgetCache.Count > 512)
            {
                foreach (var kv in _publicWidgetCache)
                {
                    if (kv.Value.ExpiresAtUtc <= nowUtc) _publicWidgetCache.TryRemove(kv.Key, out _);
                }
                if (_publicWidgetCache.Count > 512) _publicWidgetCache.Clear();
            }
            _publicWidgetCache[cacheKey] = new PublicWidgetCacheEntry
            {
                Result = sanitized,
                ExpiresAtUtc = nowUtc.AddSeconds(ttlSec)
            };

            await WriteJsonAsync(context, sanitized).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    private bool CheckPublicRateLimit(HttpContext context)
    {
        var clientKey = "pub:" + (context.Connection.RemoteIpAddress?.ToString() ?? "local");
        if (_publicRateLimiter.Allow(clientKey)) return true;

        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers["Retry-After"] = "60";
        return false;
    }

    private void ApplyPublicSecurityHeaders(HttpContext context)
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";

        if (!_options.PublicDashboards.AllowIframeEmbedding)
        {
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; font-src 'self'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        }
        else
        {
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; font-src 'self'; object-src 'none'; base-uri 'none'; form-action 'none'";
        }
    }

    private async Task<DashboardDefinition?> FindActivePublicDashboardAsync(string token, CancellationToken ct)
    {
        var all = await _store.GetDashboardsAsync(ct).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        DashboardDefinition? matched = null;

        // Constant-time scan across public dashboards to avoid timing side-channels
        for (var i = 0; i < all.Count; i++)
        {
            var d = all[i];
            if (!d.IsPublic || string.IsNullOrEmpty(d.PublicToken)) continue;
            var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(d.PublicToken));
            if (CryptographicOperations.FixedTimeEquals(tokenHash, candidateHash))
            {
                matched = d;
            }
        }

        if (matched is null) return null;
        if (matched.PublicExpiresAtUtc.HasValue && matched.PublicExpiresAtUtc.Value <= now) return null;
        return matched;
    }

    internal static bool IsPublicSafeDataSource(WidgetDataSource source)
        => source switch
        {
            // Strictly block raw logs, raw traces, stack traces, internal SQL/Redis dependencies, and alert messages
            WidgetDataSource.RecentLogs => false,
            WidgetDataSource.RecentTraces => false,
            WidgetDataSource.ExceptionBreakdown => false,
            WidgetDataSource.ActiveAlerts => false,
            WidgetDataSource.DependencyBreakdown => false,
            _ => true
        };

    private static WidgetQueryResult SanitizePublicWidgetResult(WidgetQueryResult raw)
    {
        var clean = new WidgetQueryResult
        {
            DataSource = raw.DataSource,
            PrimaryValue = raw.PrimaryValue,
            SecondaryValue = raw.SecondaryValue,
            Unit = raw.Unit,
            Summary = raw.Summary,
            Columns = raw.Columns.Where(c => !IsSensitivePublicColumn(c)).ToList(),
            Points = new List<WidgetSeriesPoint>(raw.Points.Count),
            Rows = new List<Dictionary<string, string>>(raw.Rows.Count)
        };

        for (var i = 0; i < raw.Points.Count; i++)
        {
            var p = raw.Points[i];
            var safeMeta = new Dictionary<string, string>();
            // Preserve only non-identifying numeric heatmap bucket counts
            if (p.Metadata != null && p.Metadata.TryGetValue("slow", out var slowVal))
            {
                safeMeta["slow"] = slowVal;
            }
            clean.Points.Add(new WidgetSeriesPoint
            {
                TimestampUtc = p.TimestampUtc,
                Label = p.Label,
                Value = p.Value,
                SecondaryValue = p.SecondaryValue,
                Category = p.Category,
                Metadata = safeMeta
            });
        }

        for (var i = 0; i < raw.Rows.Count; i++)
        {
            var srcRow = raw.Rows[i];
            var dstRow = new Dictionary<string, string>(srcRow.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in srcRow)
            {
                if (!IsSensitivePublicColumn(kv.Key))
                {
                    dstRow[kv.Key] = kv.Value;
                }
            }
            clean.Rows.Add(dstRow);
        }

        return clean;
    }

    private static bool IsSensitivePublicColumn(string colName)
        => colName.Equals("TraceId", StringComparison.OrdinalIgnoreCase) ||
           colName.Equals("SpanId", StringComparison.OrdinalIgnoreCase) ||
           colName.Equals("InstanceId", StringComparison.OrdinalIgnoreCase) ||
           colName.Equals("Message", StringComparison.OrdinalIgnoreCase) ||
           colName.Equals("Exception", StringComparison.OrdinalIgnoreCase);

    private static string GeneratePublicToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(24); // 192 bits of cryptographic entropy
        var b64Url = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return "pub_" + b64Url;
    }

    private static string ClampPublicRangeCode(string? requested, string serverCeiling)
    {
        var ceilingIdx = FindRangeIndex(serverCeiling, defaultIdx: PublicTimeRangeLadder.Length - 1);
        var reqIdx = FindRangeIndex(requested, defaultIdx: Math.Min(7, ceilingIdx)); // default 24h
        return PublicTimeRangeLadder[Math.Min(reqIdx, ceilingIdx)].Code;
    }

    private static List<string> GetAllowedPublicRanges(string maxRangeCode)
    {
        var maxIdx = FindRangeIndex(maxRangeCode, defaultIdx: 7);
        var list = new List<string>(maxIdx + 1);
        for (var i = 0; i <= maxIdx; i++)
        {
            list.Add(PublicTimeRangeLadder[i].Code);
        }
        return list;
    }

    private static int FindRangeIndex(string? code, int defaultIdx)
    {
        if (string.IsNullOrWhiteSpace(code)) return defaultIdx;
        var norm = code.Trim().ToLowerInvariant();
        for (var i = 0; i < PublicTimeRangeLadder.Length; i++)
        {
            if (PublicTimeRangeLadder[i].Code == norm) return i;
        }
        return defaultIdx;
    }

    private void InvalidatePublicDashboardCache(string dashboardId)
    {
        var prefix = dashboardId + "|";
        foreach (var key in _publicWidgetCache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _publicWidgetCache.TryRemove(key, out _);
            }
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task WriteRollupOverviewAsync(
        HttpContext context,
        IReadOnlyList<HourlyTelemetryRollup> rollups,
        DateTime fromUtc,
        DateTime toUtc,
        string service,
        string env,
        string instance,
        IReadOnlyList<DiagnosticAlert> activeAlerts,
        double slowThresholdMs,
        HashSet<string>? allowedServices)
    {
        long total = 0;
        long errorCount = 0;
        long slowCount = 0;
        double sumDur = 0;
        double maxDur = 0;
        long totalMem = 0;

        for (var i = 0; i < rollups.Count; i++)
        {
            var r = rollups[i];
            total += r.RequestCount;
            errorCount += r.ErrorCount;
            slowCount += r.SlowCount;
            sumDur += r.SumDurationMs;
            if (r.MaxDurationMs > maxDur) maxDur = r.MaxDurationMs;
            totalMem += r.SumMemoryBytes;
        }

        var avgLatency = total > 0 ? Math.Round(sumDur / total, 2) : 0.0;
        var errorRatePercent = total > 0 ? Math.Round((double)errorCount / total * 100.0, 2) : 0.0;
        var elapsedSec = Math.Max(1.0, (toUtc - fromUtc).TotalSeconds);
        var rps = Math.Round(total / elapsedSec, 2);

        var categoryBreakdown = rollups
            .GroupBy(r => string.IsNullOrWhiteSpace(r.Category) ? "General" : r.Category, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var c = g.Sum(x => x.RequestCount);
                return new
                {
                    category = g.First().Category,
                    count = c,
                    avgLatencyMs = c > 0 ? Math.Round(g.Sum(x => x.SumDurationMs) / c, 2) : 0.0,
                    errorCount = g.Sum(x => x.ErrorCount)
                };
            })
            .OrderByDescending(c => c.count)
            .ToList();

        var groupedOps = rollups
            .GroupBy(r => r.Endpoint, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var c = g.Sum(x => x.RequestCount);
                var avg = c > 0 ? Math.Round(g.Sum(x => x.SumDurationMs) / c, 2) : 0.0;
                var mx = Math.Round(g.Max(x => x.MaxDurationMs), 2);
                return new
                {
                    operationName = g.First().Endpoint,
                    category = g.First().Category,
                    count = c,
                    avgLatencyMs = avg,
                    p95LatencyMs = mx,
                    maxLatencyMs = mx,
                    errorCount = g.Sum(x => x.ErrorCount),
                    avgMemoryBytes = c > 0 ? g.Sum(x => x.SumMemoryBytes) / c : 0L
                };
            })
            .ToList();

        var hourlyTimeline = rollups
            .GroupBy(r => r.BucketHourUtc)
            .OrderBy(g => g.Key)
            .TakeLast(48)
            .Select(g =>
            {
                var c = g.Sum(x => x.RequestCount);
                var avg = c > 0 ? Math.Round(g.Sum(x => x.SumDurationMs) / c, 2) : 0.0;
                return new
                {
                    traceId = string.Empty,
                    spanId = string.Empty,
                    operationName = $"{c:N0} req/hr",
                    category = "Rollup",
                    startTimestampUtc = g.Key,
                    durationMs = avg,
                    memoryAllocatedBytes = c > 0 ? g.Sum(x => x.SumMemoryBytes) / c : 0L,
                    hasError = g.Sum(x => x.ErrorCount) > 0,
                    isSlow = avg >= slowThresholdMs
                };
            })
            .ToList();

        var rawRecentTracesForErrors = await _store.GetTracesInRangeAsync(fromUtc, toUtc, service, env, instance, 200, context.RequestAborted).ConfigureAwait(false);
        var recentTracesForErrors = FilterByAllowedServices(rawRecentTracesForErrors, t => t.ServiceName, allowedServices);
        var recentErrors = recentTracesForErrors
            .Where(IsErrorTrace)
            .OrderByDescending(t => t.StartTimestampUtc)
            .Take(8)
            .Select(t => new
            {
                traceId = t.TraceId,
                spanId = t.SpanId,
                operationName = t.OperationName,
                exceptionType = t.Exception?.Type ?? $"HTTP {t.HttpStatusCode}",
                message = t.Exception?.Message ?? t.HttpDetails?.ErrorMessage ?? "Request failed",
                timestampUtc = t.StartTimestampUtc
            })
            .ToList();

        var liveRuntime = _runtimeCollector?.Collect();
        var runtime = new
        {
            cpuUsagePercent = liveRuntime?.CpuUsagePercent ?? 0.0,
            gcHeapBytes = liveRuntime?.ManagedHeapBytes ?? GC.GetTotalMemory(false),
            workingSetBytes = liveRuntime?.WorkingSetBytes ?? Environment.WorkingSet,
            privateMemoryBytes = liveRuntime?.PrivateMemoryBytes ?? 0L,
            allocationRateBytesPerSec = liveRuntime?.AllocationRateBytesPerSec ?? 0.0,
            gen0Collections = liveRuntime?.Gen0Collections ?? GC.CollectionCount(0),
            gen1Collections = liveRuntime?.Gen1Collections ?? GC.CollectionCount(1),
            gen2Collections = liveRuntime?.Gen2Collections ?? GC.CollectionCount(2),
            lohSizeBytes = liveRuntime?.LohSizeBytes ?? 0L,
            gcPauseTimePercentage = liveRuntime?.GcPauseTimePercentage ?? 0.0,
            threadCount = liveRuntime?.ThreadPoolWorkerThreads ?? ThreadPool.ThreadCount,
            completionPortThreads = liveRuntime?.ThreadPoolCompletionPortThreads ?? 0,
            pendingWorkItems = liveRuntime?.ThreadPoolQueueLength ?? ThreadPool.PendingWorkItemCount,
            processExceptionCount = liveRuntime?.ExceptionCount ?? 0L,
            uptimeSeconds = liveRuntime?.UptimeSeconds ?? Math.Max(0, (long)(DateTime.UtcNow - _startedAtUtc).TotalSeconds),
            frameworkDescription = RuntimeInformation.FrameworkDescription,
            osDescription = RuntimeInformation.OSDescription,
            processorCount = Environment.ProcessorCount,
            storageMode = _store.ProviderName,
            samplingRate = _runtimeOptions.Sampling.Rate
        };

        var allServices = allowedServices != null
            ? allowedServices.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList()
            : rollups.Select(r => r.ServiceName).Where(s => !string.IsNullOrWhiteSpace(s)).Append(_runtimeOptions.ServiceName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).ToList();
        var allEnvs = rollups.Select(r => r.Environment).Where(s => !string.IsNullOrWhiteSpace(s)).Append(_runtimeOptions.Environment).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).ToList();
        var allInstances = rollups.Select(r => r.InstanceId).Where(s => !string.IsNullOrWhiteSpace(s)).Append(_runtimeOptions.InstanceId).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).ToList();

        await WriteJsonAsync(context, new
        {
            totalTraces = total,
            successCount = Math.Max(0, total - errorCount),
            rps,
            avgLatencyMs = avgLatency,
            p50LatencyMs = avgLatency,
            p95LatencyMs = Math.Round(maxDur, 2),
            p99LatencyMs = Math.Round(maxDur, 2),
            maxLatencyMs = Math.Round(maxDur, 2),
            activeAlerts = activeAlerts.Count,
            memoryAllocatedBytes = totalMem,
            errorCount,
            errorRatePercent,
            exceptionCount = errorCount,
            slowCount,
            slowThresholdMs,
            categoryBreakdown,
            topSlowOperations = groupedOps.OrderByDescending(o => o.avgLatencyMs).Take(6).ToList(),
            topBusiestOperations = groupedOps.OrderByDescending(o => o.count).Take(6).ToList(),
            recentTimeline = hourlyTimeline,
            recentErrors,
            recentAlerts = activeAlerts.Take(5).Select(a => new
            {
                id = a.Id,
                ruleName = a.RuleName,
                message = a.Message,
                severity = a.Severity.ToString(),
                state = a.State.ToString(),
                traceId = a.TraceId,
                timestampUtc = a.TimestampUtc
            }),
            runtime,
            pipelineStats = _engine.GetPipelineStats(),
            dimensions = new { services = allServices, environments = allEnvs, instances = allInstances }
        }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleDeleteDashboardApiAsync(HttpContext context, string id)
    {
        var deleted = await _store.DeleteDashboardAsync(id, context.RequestAborted).ConfigureAwait(false);
        InvalidatePublicDashboardCache(id);
        if (!deleted)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { deleted = false }).ConfigureAwait(false);
            return;
        }
        await _authService.RecordAuditAsync(context, "DashboardDeleted", id, "Deleted custom dashboard").ConfigureAwait(false);
        await WriteJsonAsync(context, new { deleted = true, id }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleDashboardWidgetQueryAsync(HttpContext context)
    {
        WidgetQueryRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<WidgetQueryRequest>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid widget query payload." }).ConfigureAwait(false);
            return;
        }

        request ??= new WidgetQueryRequest();
        var allowedServices = DashboardAuthService.GetAllowedServices(context.User);
        if (allowedServices != null && !string.IsNullOrWhiteSpace(request.ServiceName) && !allowedServices.Contains(request.ServiceName.Trim()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await WriteJsonAsync(context, new { error = "Access to the requested service is not permitted for your account." }).ConfigureAwait(false);
            return;
        }

        var result = await _widgetEngine.ExecuteAsync(request, context.RequestAborted, allowedServices).ConfigureAwait(false);
        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleSettingsApiAsync(HttpContext context)
    {
        var storageStats = await _store.GetStorageStatsAsync(context.RequestAborted).ConfigureAwait(false);
        var pipelineStats = _engine.GetPipelineStats();

        var settings = new
        {
            serviceName = _runtimeOptions.ServiceName,
            environment = _runtimeOptions.Environment,
            instanceId = _runtimeOptions.InstanceId,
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
            pipeline = new
            {
                queueCapacity = _runtimeOptions.Pipeline.QueueCapacity,
                batchSize = _runtimeOptions.Pipeline.BatchSize,
                flushIntervalMs = _runtimeOptions.Pipeline.FlushIntervalMs,
                dropPolicy = _runtimeOptions.Pipeline.DropPolicy.ToString(),
                stats = pipelineStats
            },
            storage = storageStats,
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
        };

        await WriteJsonAsync(context, settings).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleCompareApiAsync(HttpContext context)
    {
        var baseId = context.Request.Query["baseId"].ToString();
        var targetId = context.Request.Query["targetId"].ToString();

        if (string.IsNullOrWhiteSpace(baseId) || string.IsNullOrWhiteSpace(targetId))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Both baseId and targetId are required." }).ConfigureAwait(false);
            return;
        }

        var baseSnapshot = await _store.GetTraceByIdAsync(baseId, context.RequestAborted).ConfigureAwait(false);
        var targetSnapshot = await _store.GetTraceByIdAsync(targetId, context.RequestAborted).ConfigureAwait(false);

        if (baseSnapshot is null || targetSnapshot is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "One or both trace snapshots could not be found." }).ConfigureAwait(false);
            return;
        }

        if (!DashboardAuthService.IsServiceAllowed(context.User, baseSnapshot.ServiceName) ||
            !DashboardAuthService.IsServiceAllowed(context.User, targetSnapshot.ServiceName))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await WriteJsonAsync(context, new { error = "Access to one or both selected traces is not permitted for your account." }).ConfigureAwait(false);
            return;
        }

        var comparison = SnapshotComparer.Compare(baseSnapshot, targetSnapshot);
        var payload = new
        {
            comparison,
            baseTrace = MapCompareSide(baseSnapshot),
            targetTrace = MapCompareSide(targetSnapshot)
        };

        await WriteJsonAsync(context, payload).ConfigureAwait(false);
    }

    private async Task<(bool Allowed, IReadOnlyList<TraceSnapshot> Traces)> LoadExportTracesAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return (false, Array.Empty<TraceSnapshot>());
        var (fromUtc, toUtc, service, env, instance, allowedServices) = (scoped.FromUtc, scoped.ToUtc, scoped.Service, scoped.Env, scoped.Instance, scoped.AllowedServices);
        if (allowedServices is { Count: 0 }) return (true, Array.Empty<TraceSnapshot>());

        var q = context.Request.Query;
        var queryText = q["query"].ToString();
        var category = q["category"].ToString();
        var endpoint = q["endpoint"].ToString();
        var onlySlow = bool.TryParse(q["onlySlow"], out var s) && s;
        var onlyErrors = bool.TryParse(q["onlyErrors"], out var e) && e;
        var limit = Math.Max(100, Math.Min(10000, _runtimeOptions.Storage.MaxSnapshotsInMemory));

        var hasQueryFilters = !string.IsNullOrWhiteSpace(queryText) ||
                              !string.IsNullOrWhiteSpace(category) ||
                              !string.IsNullOrWhiteSpace(endpoint) ||
                              onlySlow ||
                              onlyErrors;

        IReadOnlyList<TraceSnapshot> raw;
        if (hasQueryFilters)
        {
            var paged = await _store.QueryTracesAsync(new TraceQueryOptions
            {
                Query = queryText,
                Category = category,
                Endpoint = endpoint,
                FromUtc = fromUtc,
                ToUtc = toUtc,
                ServiceName = service,
                Environment = env,
                InstanceId = instance,
                OnlySlow = onlySlow,
                OnlyErrors = onlyErrors,
                SlowThresholdMs = _runtimeOptions.Filters.SlowRequestThresholdMs,
                Page = 1,
                PageSize = Math.Min(limit, 500)
            }, context.RequestAborted).ConfigureAwait(false);
            raw = paged.Items;
        }
        else if (fromUtc.HasValue || toUtc.HasValue || !string.IsNullOrEmpty(service) || !string.IsNullOrEmpty(env) || !string.IsNullOrEmpty(instance))
        {
            raw = await _store.GetTracesInRangeAsync(fromUtc, toUtc, service, env, instance, limit, context.RequestAborted).ConfigureAwait(false);
        }
        else
        {
            raw = await _store.GetTracesAsync(limit, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }

        return (true, FilterByAllowedServices(raw, t => t.ServiceName, allowedServices));
    }

    private async Task HandleExportJsonAsync(HttpContext context)
    {
        var (allowed, traces) = await LoadExportTracesAsync(context).ConfigureAwait(false);
        if (!allowed) return;
        await _authService.RecordAuditAsync(context, "ExportTraces", "JSON", $"Exported {traces.Count} trace(s)").ConfigureAwait(false);

        context.Response.ContentType = "application/json";
        context.Response.Headers["Content-Disposition"] = "attachment; filename=runtimelens-traces.json";

        var exporter = new JsonExportProvider();
        await exporter.ExportAsync(traces, context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleExportCsvAsync(HttpContext context)
    {
        var (allowed, traces) = await LoadExportTracesAsync(context).ConfigureAwait(false);
        if (!allowed) return;
        await _authService.RecordAuditAsync(context, "ExportTraces", "CSV", $"Exported {traces.Count} trace(s)").ConfigureAwait(false);

        context.Response.ContentType = "text/csv; charset=utf-8";
        context.Response.Headers["Content-Disposition"] = "attachment; filename=runtimelens-traces.csv";

        var exporter = new CsvExportProvider();
        await exporter.ExportAsync(traces, context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleExportLogsJsonAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return;
        var (fromUtc, toUtc, service, env, instance, allowedServices) = (scoped.FromUtc, scoped.ToUtc, scoped.Service, scoped.Env, scoped.Instance, scoped.AllowedServices);
        var q = context.Request.Query;
        LogSeverity? exactSev = Enum.TryParse<LogSeverity>(q["severity"].ToString(), true, out var sVal) ? sVal : null;
        IReadOnlyList<LogRecord> items;
        if (allowedServices is { Count: 0 })
        {
            items = Array.Empty<LogRecord>();
        }
        else
        {
            var logs = await _store.QueryLogsAsync(new LogQueryOptions
            {
                Query = q["query"].ToString(),
                Severity = exactSev,
                OnlyErrors = bool.TryParse(q["onlyErrors"], out var oe) && oe,
                FromUtc = fromUtc,
                ToUtc = toUtc,
                ServiceName = service,
                Environment = env,
                InstanceId = instance,
                Page = 1,
                PageSize = 500
            }, context.RequestAborted).ConfigureAwait(false);
            items = FilterByAllowedServices(logs.Items, l => l.ServiceName, allowedServices);
        }
        await _authService.RecordAuditAsync(context, "ExportLogs", "JSON", $"Exported {items.Count} log(s)").ConfigureAwait(false);
        context.Response.ContentType = "application/json";
        context.Response.Headers["Content-Disposition"] = "attachment; filename=runtimelens-logs.json";

        var exporter = new JsonExportProvider();
        await exporter.ExportLogsAsync(items, context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleExportLogsCsvAsync(HttpContext context)
    {
        var scoped = await TryResolveScopedFiltersAsync(context).ConfigureAwait(false);
        if (!scoped.Allowed) return;
        var (fromUtc, toUtc, service, env, instance, allowedServices) = (scoped.FromUtc, scoped.ToUtc, scoped.Service, scoped.Env, scoped.Instance, scoped.AllowedServices);
        var q = context.Request.Query;
        LogSeverity? exactSev = Enum.TryParse<LogSeverity>(q["severity"].ToString(), true, out var sVal) ? sVal : null;
        IReadOnlyList<LogRecord> items;
        if (allowedServices is { Count: 0 })
        {
            items = Array.Empty<LogRecord>();
        }
        else
        {
            var logs = await _store.QueryLogsAsync(new LogQueryOptions
            {
                Query = q["query"].ToString(),
                Severity = exactSev,
                OnlyErrors = bool.TryParse(q["onlyErrors"], out var oe) && oe,
                FromUtc = fromUtc,
                ToUtc = toUtc,
                ServiceName = service,
                Environment = env,
                InstanceId = instance,
                Page = 1,
                PageSize = 500
            }, context.RequestAborted).ConfigureAwait(false);
            items = FilterByAllowedServices(logs.Items, l => l.ServiceName, allowedServices);
        }
        await _authService.RecordAuditAsync(context, "ExportLogs", "CSV", $"Exported {items.Count} log(s)").ConfigureAwait(false);
        context.Response.ContentType = "text/csv; charset=utf-8";
        context.Response.Headers["Content-Disposition"] = "attachment; filename=runtimelens-logs.csv";

        var exporter = new CsvExportProvider();
        await exporter.ExportLogsAsync(items, context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task<(bool Allowed, DateTime? FromUtc, DateTime? ToUtc, string Service, string Env, string Instance, HashSet<string>? AllowedServices)> TryResolveScopedFiltersAsync(HttpContext context)
    {
        var (fromUtc, toUtc, service, env, instance) = ParseGlobalFilters(context);
        var allowedServices = DashboardAuthService.GetAllowedServices(context.User);

        if (allowedServices != null)
        {
            if (!string.IsNullOrWhiteSpace(service))
            {
                if (!allowedServices.Contains(service.Trim()))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await WriteJsonAsync(context, new { error = "Access to the requested service is not permitted for your account." }).ConfigureAwait(false);
                    return (false, fromUtc, toUtc, service, env, instance, allowedServices);
                }
            }
            else if (allowedServices.Count == 1)
            {
                service = allowedServices.First();
            }
        }

        return (true, fromUtc, toUtc, service, env, instance, allowedServices);
    }

    private static List<T> FilterByAllowedServices<T>(IEnumerable<T> items, Func<T, string?> getService, HashSet<string>? allowedServices)
    {
        if (allowedServices is null)
            return items as List<T> ?? items.ToList();
        if (allowedServices.Count == 0)
            return new List<T>();

        var result = new List<T>();
        foreach (var item in items)
        {
            var svc = getService(item);
            if (!string.IsNullOrWhiteSpace(svc) && allowedServices.Contains(svc!.Trim()))
            {
                result.Add(item);
            }
        }
        return result;
    }

    private static (DateTime? FromUtc, DateTime? ToUtc, string Service, string Env, string Instance) ParseGlobalFilters(HttpContext context)
    {
        var q = context.Request.Query;
        var range = q["range"].ToString();
        DateTime? fromUtc = DateTime.TryParse(q["from"].ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedFrom) ? parsedFrom : null;
        DateTime? toUtc = DateTime.TryParse(q["to"].ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedTo) ? parsedTo : null;

        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value > toUtc.Value)
        {
            (fromUtc, toUtc) = (toUtc, fromUtc);
        }

        if (!fromUtc.HasValue && !string.IsNullOrWhiteSpace(range) && !range.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            var (resolvedFrom, resolvedTo) = ResolveRelativeRangeUtc(range, DateTime.UtcNow);
            fromUtc = resolvedFrom;
            toUtc ??= resolvedTo;
        }

        return (fromUtc, toUtc, q["service"].ToString(), q["env"].ToString(), q["instance"].ToString());
    }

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

    private static object MapAlertDto(DiagnosticAlert a) => new
    {
        id = a.Id,
        ruleId = a.RuleId,
        ruleName = a.RuleName,
        message = a.Message,
        severity = a.Severity.ToString(),
        state = a.State.ToString(),
        traceId = a.TraceId,
        serviceName = a.ServiceName,
        triggerValue = a.TriggerValue,
        thresholdValue = a.ThresholdValue,
        timestampUtc = a.TimestampUtc,
        acknowledgedAtUtc = a.AcknowledgedAtUtc,
        acknowledgedBy = a.AcknowledgedBy,
        resolvedAtUtc = a.ResolvedAtUtc
    };

    private static object MapCompareSide(TraceSnapshot snap) => new
    {
        traceId = snap.TraceId,
        spanId = snap.SpanId,
        operationName = snap.OperationName,
        category = snap.Category,
        durationMs = snap.DurationMs,
        memoryAllocatedBytes = snap.MemoryAllocatedBytes,
        gen0Collections = snap.Gen0Collections,
        gen1Collections = snap.Gen1Collections,
        gen2Collections = snap.Gen2Collections,
        hasError = IsErrorTrace(snap),
        startTimestampUtc = snap.StartTimestampUtc
    };

    private static bool IsErrorTrace(TraceSnapshot t)
        => t.Exception != null || (t.HttpStatusCode.HasValue && t.HttpStatusCode.Value >= 500);

    private static bool EnsureMethod(HttpContext context, Func<string, bool> predicate)
    {
        if (predicate(context.Request.Method)) return true;
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        return false;
    }

    private static bool IsRateLimitedEndpoint(string relativePath, string method)
        => relativePath.StartsWith("/api/export/", StringComparison.OrdinalIgnoreCase) ||
           relativePath.StartsWith("/api/logs/export/", StringComparison.OrdinalIgnoreCase) ||
           relativePath.Equals("/api/clear", StringComparison.OrdinalIgnoreCase) ||
           relativePath.Equals("/api/alerts/clear", StringComparison.OrdinalIgnoreCase) ||
           relativePath.StartsWith("/api/alerts/notifications/test", StringComparison.OrdinalIgnoreCase) ||
           (HttpMethods.IsPost(method) && relativePath.StartsWith("/api/dashboards", StringComparison.OrdinalIgnoreCase));

    private static void ApplyDefensiveHeaders(HttpContext context, bool isAsset)
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Cache-Control"] = isAsset ? "public, max-age=300" : "no-store";
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private static Task WriteJsonAsync<T>(HttpContext context, T payload)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsJsonAsync(payload, ApiJsonOptions, context.RequestAborted);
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

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleAuthAltchaApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var clientKey = "altcha:" + (context.Connection.RemoteIpAddress?.ToString() ?? "local");
        if (!_authService.AltchaRateLimiter.Allow(clientKey))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers["Retry-After"] = "60";
            await WriteJsonAsync(context, new { error = "Too many verification requests. Please try again shortly.", code = "RATE_LIMITED" }).ConfigureAwait(false);
            return;
        }

        ApplyDefensiveHeaders(context, isAsset: false);
        var challenge = _authService.Altcha.CreateChallenge();
        await WriteJsonAsync(context, challenge).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleAuthLoginApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        ApplyDefensiveHeaders(context, isAsset: false);

        var clientKey = "login:" + (context.Connection.RemoteIpAddress?.ToString() ?? "local");
        if (!_authService.LoginRateLimiter.Allow(clientKey))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers["Retry-After"] = "60";
            await _authService.RecordAuditAsync(context, "LoginFailed", "login", "Rate limit exceeded", success: false, usernameOverride: "anonymous").ConfigureAwait(false);
            await WriteJsonAsync(context, new { error = "Too many login attempts. Please wait a minute and try again.", code = "RATE_LIMITED" }).ConfigureAwait(false);
            return;
        }

        LoginRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<LoginRequest>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid login request payload." }).ConfigureAwait(false);
            return;
        }

        var username = req?.Username?.Trim() ?? string.Empty;
        var password = req?.Password ?? string.Empty;

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Username and password are required.", code = "MISSING_CREDENTIALS" }).ConfigureAwait(false);
            return;
        }

        if (_options.Authentication.RequireAltcha && !_authService.Altcha.VerifyPayload(req?.Altcha))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await _authService.RecordAuditAsync(context, "LoginFailed", username, "Security verification challenge failed", success: false, usernameOverride: username).ConfigureAwait(false);
            await WriteJsonAsync(context, new { error = "Security verification failed. Please retry.", code = "ALTCHA_INVALID" }).ConfigureAwait(false);
            return;
        }

        var user = await _authService.AuthenticateCredentialsAsync(username, password, context.RequestAborted).ConfigureAwait(false);
        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await _authService.RecordAuditAsync(context, "LoginFailed", username, "Invalid credentials or disabled account", success: false, usernameOverride: username).ConfigureAwait(false);
            await WriteJsonAsync(context, new { error = "Invalid username or password.", code = "INVALID_CREDENTIALS" }).ConfigureAwait(false);
            return;
        }

        _authService.SetSessionCookie(context, user);
        DashboardAuthService.AttachPrincipal(context, user, authenticationType: "RuntimeLensSession");
        await _authService.RecordAuditAsync(
            context,
            "LoginSuccess",
            user.Username,
            "Interactive dashboard sign-in",
            success: true,
            usernameOverride: user.Username,
            roleOverride: user.Role.ToString()).ConfigureAwait(false);

        await WriteJsonAsync(context, new
        {
            authenticated = true,
            user = MapUserDto(user)
        }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleAuthLogoutApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (context.User?.Identity?.IsAuthenticated == true)
        {
            await _authService.RecordAuditAsync(context, "Logout", context.User.Identity.Name ?? string.Empty, "Signed out of dashboard").ConfigureAwait(false);
        }

        _authService.ClearSessionCookie(context);
        ApplyDefensiveHeaders(context, isAsset: false);
        await WriteJsonAsync(context, new { loggedOut = true }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleAuthMeApiAsync(HttpContext context)
    {
        ApplyDefensiveHeaders(context, isAsset: false);
        var isAuthenticated = context.User?.Identity?.IsAuthenticated == true;
        var currentUser = isAuthenticated && _authService.IsUserManagementActive
            ? BuildCurrentUserPayload(context.User!)
            : null;

        await WriteJsonAsync(context, new
        {
            authenticated = isAuthenticated,
            userManagementEnabled = _authService.IsUserManagementActive,
            altchaRequired = _authService.IsUserManagementActive && _options.Authentication.RequireAltcha,
            user = currentUser
        }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleUpdateProfileApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "User profile management requires persistent storage and enabled authentication." }).ConfigureAwait(false);
            return;
        }

        var userId = DashboardAuthService.GetUserId(context.User);
        if (string.IsNullOrWhiteSpace(userId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await WriteJsonAsync(context, new { error = "Authentication required." }).ConfigureAwait(false);
            return;
        }

        UpdateProfileRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<UpdateProfileRequest>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid profile update payload." }).ConfigureAwait(false);
            return;
        }

        req ??= new UpdateProfileRequest();

        await _authService.EnsureRootUserSeededAsync(context.RequestAborted).ConfigureAwait(false);
        var user = await _authService.UserStore.GetUserByIdAsync(userId, context.RequestAborted).ConfigureAwait(false);
        if (user is null || !user.IsActive)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "User account not found." }).ConfigureAwait(false);
            return;
        }

        var changes = new List<string>();

        if (req.DisplayName != null)
        {
            var dn = req.DisplayName.Trim();
            if (dn.Length == 0)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = "Display name cannot be empty." }).ConfigureAwait(false);
                return;
            }
            if (dn.Length > 80) dn = dn.Substring(0, 80);
            if (!string.Equals(user.DisplayName, dn, StringComparison.Ordinal))
            {
                user.DisplayName = dn;
                changes.Add("displayName");
            }
        }

        if (!string.IsNullOrEmpty(req.NewPassword))
        {
            if (string.IsNullOrEmpty(req.CurrentPassword) ||
                !PasswordHasher.VerifyPassword(req.CurrentPassword!, user.PasswordHash, user.PasswordSalt))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = "Current password is incorrect." }).ConfigureAwait(false);
                return;
            }

            if (req.NewPassword!.Length < 8 || req.NewPassword.Length > 128)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = "New password must be between 8 and 128 characters." }).ConfigureAwait(false);
                return;
            }

            var (hash, salt) = PasswordHasher.HashPassword(req.NewPassword);
            user.PasswordHash = hash;
            user.PasswordSalt = salt;
            changes.Add("passwordChanged");
        }

        if (changes.Count > 0)
        {
            user.UpdatedAtUtc = DateTime.UtcNow;
            await _authService.UserStore.SaveUserAsync(user, context.RequestAborted).ConfigureAwait(false);

            // Refresh session cookie & principal so updated DisplayName takes effect immediately
            if (context.Request.Cookies.ContainsKey(DashboardAuthService.SessionCookieName))
            {
                _authService.SetSessionCookie(context, user);
            }
            DashboardAuthService.AttachPrincipal(context, user, context.User?.Identity?.AuthenticationType ?? "RuntimeLensSession");

            await _authService.RecordAuditAsync(
                context,
                "ProfileUpdated",
                user.Username,
                string.Join(", ", changes)).ConfigureAwait(false);
        }

        ApplyDefensiveHeaders(context, isAsset: false);
        await WriteJsonAsync(context, new
        {
            updated = changes.Count > 0,
            user = MapUserDto(user)
        }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleGetServicesApiAsync(HttpContext context)
    {
        var allowedServices = DashboardAuthService.GetAllowedServices(context.User);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (allowedServices != null)
        {
            foreach (var s in allowedServices) set.Add(s);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(_runtimeOptions.ServiceName))
                set.Add(_runtimeOptions.ServiceName.Trim());

            var traces = await _store.GetTracesAsync(1500, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            for (var i = 0; i < traces.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(traces[i].ServiceName))
                    set.Add(traces[i].ServiceName.Trim());
            }

            var logs = await _store.QueryLogsAsync(new LogQueryOptions { Page = 1, PageSize = 500 }, context.RequestAborted).ConfigureAwait(false);
            for (var i = 0; i < logs.Items.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(logs.Items[i].ServiceName))
                    set.Add(logs.Items[i].ServiceName.Trim());
            }

            if (_store is ITelemetryRollupStore rollupStore)
            {
                var rollups = await rollupStore.GetHourlyRollupsAsync(DateTime.UtcNow.AddDays(-30), null, null, null, null, context.RequestAborted).ConfigureAwait(false);
                for (var i = 0; i < rollups.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(rollups[i].ServiceName))
                        set.Add(rollups[i].ServiceName.Trim());
                }
            }
        }

        var ordered = set.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        await WriteJsonAsync(context, new { services = ordered }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleGetUsersApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "User management requires persistent storage and enabled authentication." }).ConfigureAwait(false);
            return;
        }

        await _authService.EnsureRootUserSeededAsync(context.RequestAborted).ConfigureAwait(false);
        var users = await _authService.UserStore.GetUsersAsync(context.RequestAborted).ConfigureAwait(false);
        var dtos = users
            .OrderByDescending(u => u.IsRoot)
            .ThenBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .Select(MapUserDto)
            .ToList();

        await WriteJsonAsync(context, dtos).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleCreateUserApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "User management requires persistent storage and enabled authentication." }).ConfigureAwait(false);
            return;
        }

        CreateUserRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<CreateUserRequest>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid user payload." }).ConfigureAwait(false);
            return;
        }

        var username = req?.Username?.Trim() ?? string.Empty;
        var password = req?.Password ?? string.Empty;
        var displayName = string.IsNullOrWhiteSpace(req?.DisplayName) ? username : req!.DisplayName.Trim();

        if (!UsernamePattern.IsMatch(username))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Username must be 3–40 characters (letters, digits, '.', '_', '-')." }).ConfigureAwait(false);
            return;
        }

        if (displayName.Length > 80)
        {
            displayName = displayName.Substring(0, 80);
        }

        if (password.Length < 8 || password.Length > 128)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Password must be between 8 and 128 characters." }).ConfigureAwait(false);
            return;
        }

        if (!Enum.TryParse<DashboardUserRole>(req?.Role, ignoreCase: true, out var role))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid role. Allowed values: Viewer, Operator, Admin." }).ConfigureAwait(false);
            return;
        }

        await _authService.EnsureRootUserSeededAsync(context.RequestAborted).ConfigureAwait(false);
        var existing = await _authService.UserStore.GetUserByUsernameAsync(username, context.RequestAborted).ConfigureAwait(false);
        if (existing != null)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await WriteJsonAsync(context, new { error = $"Username '{username}' already exists." }).ConfigureAwait(false);
            return;
        }

        var allServicesAccess = req?.AllServicesAccess ?? true;
        var allowedServices = allServicesAccess
            ? new List<string>()
            : (req?.AllowedServices ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();

        if (!allServicesAccess && allowedServices.Count == 0)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Select at least one service or grant access to all services." }).ConfigureAwait(false);
            return;
        }

        var (hash, salt) = PasswordHasher.HashPassword(password);
        var newUser = new DashboardUser
        {
            Id = "usr_" + Guid.NewGuid().ToString("N"),
            Username = username,
            DisplayName = displayName,
            PasswordHash = hash,
            PasswordSalt = salt,
            Role = role,
            IsRoot = false,
            IsActive = true,
            AllServicesAccess = allServicesAccess,
            AllowedServices = allowedServices,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        await _authService.UserStore.SaveUserAsync(newUser, context.RequestAborted).ConfigureAwait(false);
        var scopeDetail = newUser.AllServicesAccess
            ? "AllServices"
            : $"Services=[{string.Join(", ", newUser.AllowedServices)}]";
        await _authService.RecordAuditAsync(context, "UserCreated", newUser.Username, $"Role={newUser.Role}, Scope={scopeDetail}").ConfigureAwait(false);

        context.Response.StatusCode = StatusCodes.Status201Created;
        await WriteJsonAsync(context, MapUserDto(newUser)).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleUpdateUserApiAsync(HttpContext context, string userId)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "User management requires persistent storage and enabled authentication." }).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(userId))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "User ID is required." }).ConfigureAwait(false);
            return;
        }

        await _authService.EnsureRootUserSeededAsync(context.RequestAborted).ConfigureAwait(false);
        var target = await _authService.UserStore.GetUserByIdAsync(userId, context.RequestAborted).ConfigureAwait(false);
        if (target is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "User not found." }).ConfigureAwait(false);
            return;
        }

        UpdateUserRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<UpdateUserRequest>(context.Request.Body, ApiJsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Invalid user update payload." }).ConfigureAwait(false);
            return;
        }

        req ??= new UpdateUserRequest();

        var actingUserId = DashboardAuthService.GetUserId(context.User);
        var actingIsRoot = DashboardAuthService.IsRootPrincipal(context.User);

        // Protect Root user from edits by non-root Admins, and prevent demoting/disabling Root
        if (target.IsRoot)
        {
            if (!actingIsRoot && !string.Equals(actingUserId, target.Id, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await WriteJsonAsync(context, new { error = "Only the root administrator can modify the root account." }).ConfigureAwait(false);
                return;
            }

            if (req.IsActive.HasValue && !req.IsActive.Value)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = "The root administrator account cannot be deactivated." }).ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrWhiteSpace(req.Role) &&
                (!Enum.TryParse<DashboardUserRole>(req.Role, ignoreCase: true, out var requestedRootRole) || requestedRootRole != DashboardUserRole.Admin))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = "The root administrator role must remain Admin." }).ConfigureAwait(false);
                return;
            }

            if (req.AllServicesAccess.HasValue && !req.AllServicesAccess.Value)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = "The root administrator must retain access to all services." }).ConfigureAwait(false);
                return;
            }
        }

        var isSelf = string.Equals(actingUserId, target.Id, StringComparison.Ordinal);
        if (isSelf && req.IsActive.HasValue && !req.IsActive.Value)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "You cannot deactivate your own account." }).ConfigureAwait(false);
            return;
        }

        var changes = new List<string>();

        if (!string.IsNullOrWhiteSpace(req.DisplayName))
        {
            var dn = req.DisplayName.Trim();
            if (dn.Length > 80) dn = dn.Substring(0, 80);
            if (!string.Equals(target.DisplayName, dn, StringComparison.Ordinal))
            {
                target.DisplayName = dn;
                changes.Add("displayName");
            }
        }

        if (!string.IsNullOrWhiteSpace(req.Role))
        {
            if (!Enum.TryParse<DashboardUserRole>(req.Role, ignoreCase: true, out var newRole))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = "Invalid role. Allowed values: Viewer, Operator, Admin." }).ConfigureAwait(false);
                return;
            }

            if (isSelf && newRole != DashboardUserRole.Admin)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = "You cannot demote your own Admin role." }).ConfigureAwait(false);
                return;
            }

            if (target.Role != newRole)
            {
                target.Role = newRole;
                changes.Add($"role={newRole}");
            }
        }

        if (req.IsActive.HasValue && target.IsActive != req.IsActive.Value)
        {
            target.IsActive = req.IsActive.Value;
            changes.Add(target.IsActive ? "activated" : "deactivated");
        }

        if (!target.IsRoot && (req.AllServicesAccess.HasValue || req.AllowedServices != null))
        {
            var nextAllServices = req.AllServicesAccess ?? target.AllServicesAccess;
            var nextAllowed = nextAllServices
                ? new List<string>()
                : (req.AllowedServices ?? target.AllowedServices ?? new List<string>())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .ToList();

            if (!nextAllServices && nextAllowed.Count == 0)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = "Select at least one service or grant access to all services." }).ConfigureAwait(false);
                return;
            }

            var currentAllowed = target.AllowedServices ?? new List<string>();
            if (target.AllServicesAccess != nextAllServices || !currentAllowed.SequenceEqual(nextAllowed, StringComparer.OrdinalIgnoreCase))
            {
                target.AllServicesAccess = nextAllServices;
                target.AllowedServices = nextAllowed;
                changes.Add(nextAllServices ? "scope=AllServices" : $"scope=[{string.Join(",", nextAllowed)}]");
            }
        }

        if (!string.IsNullOrEmpty(req.Password))
        {
            if (req.Password.Length < 8 || req.Password.Length > 128)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = "Password must be between 8 and 128 characters." }).ConfigureAwait(false);
                return;
            }

            var (hash, salt) = PasswordHasher.HashPassword(req.Password);
            target.PasswordHash = hash;
            target.PasswordSalt = salt;
            changes.Add("passwordReset");
        }

        target.UpdatedAtUtc = DateTime.UtcNow;
        await _authService.UserStore.SaveUserAsync(target, context.RequestAborted).ConfigureAwait(false);
        await _authService.RecordAuditAsync(
            context,
            "UserUpdated",
            target.Username,
            changes.Count > 0 ? string.Join(", ", changes) : "No fields changed").ConfigureAwait(false);

        await WriteJsonAsync(context, MapUserDto(target)).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleDeleteUserApiAsync(HttpContext context, string userId)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "User management requires persistent storage and enabled authentication." }).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(userId))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "User ID is required." }).ConfigureAwait(false);
            return;
        }

        await _authService.EnsureRootUserSeededAsync(context.RequestAborted).ConfigureAwait(false);
        var target = await _authService.UserStore.GetUserByIdAsync(userId, context.RequestAborted).ConfigureAwait(false);
        if (target is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "User not found." }).ConfigureAwait(false);
            return;
        }

        if (target.IsRoot)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await WriteJsonAsync(context, new { error = "The root administrator account cannot be deleted." }).ConfigureAwait(false);
            return;
        }

        var actingUserId = DashboardAuthService.GetUserId(context.User);
        if (string.Equals(actingUserId, target.Id, StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "You cannot delete your own account." }).ConfigureAwait(false);
            return;
        }

        var deleted = await _authService.UserStore.DeleteUserAsync(userId, context.RequestAborted).ConfigureAwait(false);
        if (!deleted)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { deleted = false }).ConfigureAwait(false);
            return;
        }

        await _authService.RecordAuditAsync(context, "UserDeleted", target.Username, $"Deleted user ({target.Role})").ConfigureAwait(false);
        await WriteJsonAsync(context, new { deleted = true, id = userId }).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dashboard REST API response serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dashboard REST API response serialization.")]
    private async Task HandleGetAuditApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "Audit log requires persistent storage and enabled authentication." }).ConfigureAwait(false);
            return;
        }

        var (fromUtc, toUtc, _, _, _) = ParseGlobalFilters(context);
        var q = context.Request.Query;
        var opts = new AuditQueryOptions
        {
            Query = q["query"].ToString(),
            Username = q["username"].ToString(),
            Action = q["action"].ToString(),
            FromUtc = fromUtc,
            ToUtc = toUtc,
            Page = int.TryParse(q["page"], out var pg) ? pg : 1,
            PageSize = int.TryParse(q["pageSize"], out var ps) ? ps : 50
        };

        var result = await _authService.UserStore.QueryAuditEntriesAsync(opts, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    private static object MapUserDto(DashboardUser user) => new
    {
        id = user.Id,
        username = user.Username,
        displayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName,
        role = user.Role.ToString(),
        isRoot = user.IsRoot,
        isActive = user.IsActive,
        allServicesAccess = user.IsRoot || user.AllServicesAccess,
        allowedServices = (user.IsRoot || user.AllServicesAccess) ? new List<string>() : (user.AllowedServices ?? new List<string>()),
        createdAtUtc = user.CreatedAtUtc,
        updatedAtUtc = user.UpdatedAtUtc,
        lastLoginAtUtc = user.LastLoginAtUtc
    };

    private static object BuildCurrentUserPayload(ClaimsPrincipal principal)
    {
        var allowed = DashboardAuthService.GetAllowedServices(principal);
        return new
        {
            id = DashboardAuthService.GetUserId(principal),
            username = principal.Identity?.Name ?? string.Empty,
            displayName = principal.FindFirst(DashboardAuthService.DisplayNameClaimType)?.Value ?? principal.Identity?.Name ?? string.Empty,
            role = DashboardAuthService.GetUserRole(principal).ToString(),
            isRoot = DashboardAuthService.IsRootPrincipal(principal),
            allServicesAccess = allowed is null,
            allowedServices = allowed is null ? new List<string>() : allowed.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList()
        };
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Static localization dictionary JSON serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Static localization dictionary JSON serialization.")]
    private static string PrepareStaticBaseHtml(string html, DashboardOptions options, double slowThresholdMs, bool userMgmtEnabled)
    {
        var defaultLang = DashboardLocalization.NormalizeLanguage(options.DefaultLanguage);
        var defaultDir = DashboardLocalization.IsRtl(defaultLang) ? "rtl" : "ltr";
        var dictionary = DashboardLocalization.GetAll(defaultLang);
        foreach (var kv in dictionary)
        {
            html = html.Replace($"{{{{LOC_{kv.Key}}}}}", kv.Value);
        }

        var allLocales = DashboardLocalization.GetAllLocales();
        var supportedLangsJson = JsonSerializer.Serialize(DashboardLocalization.SupportedLanguages, ApiJsonOptions).Replace("</", "<\\/");
        var i18nJson = JsonSerializer.Serialize(allLocales).Replace("</", "<\\/");
        var theme = string.Equals(options.DefaultTheme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        var rawRange = string.IsNullOrWhiteSpace(options.DefaultTimeRange) ? "15m" : options.DefaultTimeRange.Trim().ToLowerInvariant();
        var defaultRange = rawRange == "all" || ResolveRelativeRangeUtc(rawRange, DateTime.UtcNow).FromUtc.HasValue ? rawRange : "15m";
        var routePrefix = (options.RoutePrefix ?? "/runtimelens").TrimEnd('/');

        html = html.Replace("{{DEFAULT_LANGUAGE}}", defaultLang);
        html = html.Replace("{{DEFAULT_DIR}}", defaultDir);
        html = html.Replace("{{DEFAULT_THEME}}", theme);
        html = html.Replace("{{DEFAULT_TIME_RANGE}}", defaultRange);
        html = html.Replace("{{USE_UTC_TIMESTAMP}}", options.UseUtcTimestamp.ToString().ToLowerInvariant());
        html = html.Replace("{{USER_MGMT_ENABLED}}", userMgmtEnabled.ToString().ToLowerInvariant());
        html = html.Replace("{{ALTCHA_REQUIRED}}", (userMgmtEnabled && options.Authentication.RequireAltcha).ToString().ToLowerInvariant());
        html = html.Replace("{{PUBLIC_DASHBOARDS_ENABLED}}", options.PublicDashboards.Enabled.ToString().ToLowerInvariant());
        html = html.Replace("{{ROUTE_PREFIX}}", routePrefix);
        html = html.Replace("{{SLOW_THRESHOLD_MS}}", slowThresholdMs.ToString(CultureInfo.InvariantCulture));
        html = html.Replace("{{SUPPORTED_LANGUAGES_JSON}}", supportedLangsJson);
        html = html.Replace("{{I18N_JSON}}", i18nJson);

        return html;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Serializes current authenticated user metadata for dashboard boot.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Serializes current authenticated user metadata for dashboard boot.")]
    private string RenderDashboardHtml(bool publicMode, string publicToken, bool loginMode, object? currentUser)
    {
        var currentUserJson = currentUser is null
            ? "null"
            : JsonSerializer.Serialize(currentUser, ApiJsonOptions).Replace("</", "<\\/");

        var html = _staticBaseHtml;
        html = html.Replace("{{BASIC_AUTH_ENABLED}}", publicMode ? "false" : _options.Authentication.Enabled.ToString().ToLowerInvariant());
        html = html.Replace("{{PUBLIC_MODE}}", publicMode.ToString().ToLowerInvariant());
        html = html.Replace("{{PUBLIC_TOKEN}}", publicMode ? publicToken : string.Empty);
        html = html.Replace("{{LOGIN_MODE}}", (loginMode && !publicMode).ToString().ToLowerInvariant());
        html = html.Replace("{{CURRENT_USER_JSON}}", publicMode || loginMode ? "null" : currentUserJson);
        return html;
    }
}
