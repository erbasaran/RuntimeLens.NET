using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Dashboard.Middleware;
using RuntimeLens.Dashboard.Options;
using RuntimeLens.Dashboard.Security;
using RuntimeLens.Options;
using RuntimeLens.Utils;

namespace RuntimeLens.Dashboard.Authentication;

/// <summary>
/// Scoped dashboard security middleware enforcing prefix boundary matching, signed session cookie and Basic Authentication,
/// persistent user roles (Admin/Operator/Viewer) when backed by durable storage, ASP.NET Core Authorization Policies,
/// and production-safe defaults exclusively on dashboard routes.
/// </summary>
public sealed class DashboardBasicAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly DashboardOptions _options;
    private readonly IHostEnvironment? _environment;
    private readonly IAuthorizationService? _authorizationService;
    private readonly DashboardAuthService? _authService;
    private readonly RuntimeLensOptions? _runtimeOptions;
    private readonly DashboardRateLimiter _failureLimiter;

    public DashboardBasicAuthMiddleware(
        RequestDelegate next,
        IOptions<DashboardOptions> options,
        IHostEnvironment? environment = null,
        IAuthorizationService? authorizationService = null,
        DashboardAuthService? authService = null,
        IOptions<RuntimeLensOptions>? runtimeOptions = null)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _options = options?.Value ?? new DashboardOptions();
        _environment = environment;
        _authorizationService = authorizationService;
        _authService = authService;
        _runtimeOptions = runtimeOptions?.Value;
        _failureLimiter = authService?.BasicFailureLimiter ?? new DashboardRateLimiter(_options.Authentication.LoginRateLimitPerMinute);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var routePrefix = (_options.RoutePrefix ?? "/runtimelens").TrimEnd('/');

        // Enforce strict route prefix boundary so sibling paths like "/runtimelens-public" are unaffected
        if (!RuntimeHelper.MatchesPathPrefix(path, routePrefix))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var relativePath = path.Length > routePrefix.Length ? path.Substring(routePrefix.Length) : string.Empty;

        // Pass telemetry batch ingestion route through to MapRuntimeLensIngestion (which enforces its own API key / policy)
        if (relativePath.Equals("/ingest", StringComparison.OrdinalIgnoreCase) || _runtimeOptions?.Filters.IsIngestionPath(path) == true)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var isGetOrHead = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
        var userMgmtActive = _authService?.IsUserManagementActive == true;

        // Embedded static UI assets (CSS/JS/icon) contain no telemetry and are needed by both Login and Public views
        if (isGetOrHead && DashboardAssets.IsAssetPath(relativePath) && (_options.PublicDashboards.Enabled || userMgmtActive))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Public Dashboard read-only routes bypass interactive auth ONLY for GET/HEAD when globally enabled.
        // Token authenticity, expiration, rate limiting, and sensitive-widget stripping are strictly enforced downstream.
        if (_options.PublicDashboards.Enabled && isGetOrHead && IsPublicDashboardPath(relativePath))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var access = _options.Access;
        var hasRoleRestriction = access.ViewerRoles.Count > 0 || access.OperatorRoles.Count > 0 || access.AdminRoles.Count > 0;
        var hasPolicy = !string.IsNullOrWhiteSpace(access.AuthorizationPolicy);
        var hasBasicAuth = _options.Authentication.Enabled;
        var hasAnySecurity = hasBasicAuth || hasPolicy || hasRoleRestriction;

        // 1. Production safety guard: block unconfigured anonymous access in non-Development environments
        if (!hasAnySecurity)
        {
            var isDev = _environment?.IsDevelopment() ?? true;
            if (isDev && access.AllowAnonymousInDevelopment)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            if (!isDev && access.AllowAnonymousInProduction)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                "{\"error\":\"RuntimeLens Dashboard is locked in non-Development environments by default. Configure DashboardOptions.Authentication, DashboardOptions.Access.AuthorizationPolicy, roles, or explicitly opt into AllowAnonymousInProduction.\"}",
                context.RequestAborted).ConfigureAwait(false);
            return;
        }

        // 2. Persistent User Management + Interactive Login & Signed Session Mode
        // Active ONLY when BOTH persistent storage (IRuntimeLensUserStore) AND Authentication.Enabled == true.
        if (userMgmtActive && _authService != null)
        {
            if (IsAuthEndpointPath(relativePath))
            {
                // Populate context.User for /api/auth/me and /api/auth/logout if a valid session cookie is present
                if (relativePath.Equals("/api/auth/me", StringComparison.OrdinalIgnoreCase) ||
                    relativePath.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase))
                {
                    await _authService.ValidateSessionCookieAsync(context, context.RequestAborted).ConfigureAwait(false);
                }

                await _next(context).ConfigureAwait(false);
                return;
            }

            var hasAuthorizationHeader = context.Request.Headers.ContainsKey("Authorization");
            DashboardUser? authenticatedUser = null;

            if (hasAuthorizationHeader)
            {
                if (TryReadBasicCredentials(context, out var username, out var password))
                {
                    if (await RefuseAfterTooManyFailuresAsync(context).ConfigureAwait(false)) return;

                    authenticatedUser = await _authService.AuthenticateCredentialsAsync(username, password, context.RequestAborted).ConfigureAwait(false);
                    if (authenticatedUser != null)
                    {
                        DashboardAuthService.AttachPrincipal(context, authenticatedUser, authenticationType: "Basic");
                    }
                    else
                    {
                        await RecordFailureAsync(context, username).ConfigureAwait(false);
                    }
                }

                if (authenticatedUser is null && !hasPolicy && !hasRoleRestriction)
                {
                    WriteUnauthorizedBasic(context);
                    await context.Response.WriteAsync("Unauthorized", context.RequestAborted).ConfigureAwait(false);
                    return;
                }
            }
            else if (context.Request.Cookies.ContainsKey(DashboardAuthService.SessionCookieName))
            {
                authenticatedUser = await _authService.ValidateSessionCookieAsync(context, context.RequestAborted).ConfigureAwait(false);
                if (authenticatedUser is null)
                {
                    _authService.ClearSessionCookie(context);
                }
            }

            if (authenticatedUser is null && context.User?.Identity?.IsAuthenticated != true)
            {
                // Serve the Login SPA shell for unauthenticated interactive browser visits (never leaks telemetry)
                if (HttpMethods.IsGet(context.Request.Method) &&
                    !hasAuthorizationHeader &&
                    !relativePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                {
                    context.Items[DashboardAuthService.RequireLoginItemKey] = true;
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"error\":\"Authentication required.\"}", context.RequestAborted).ConfigureAwait(false);
                return;
            }

            if (hasPolicy)
            {
                if (_authorizationService is null || context.User?.Identity?.IsAuthenticated != true)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                var authResult = await _authorizationService.AuthorizeAsync(context.User, null, access.AuthorizationPolicy!).ConfigureAwait(false);
                if (!authResult.Succeeded)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }

            // Enforce built-in persistent user role permissions (Viewer / Operator / Admin)
            if (authenticatedUser != null)
            {
                var requiredLevel = DetermineRequiredRoleLevel(relativePath, context.Request.Method);
                if (!HasPersistentRolePermission(authenticatedUser, requiredLevel))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{\"error\":\"Insufficient RuntimeLens dashboard role permissions.\"}", context.RequestAborted).ConfigureAwait(false);
                    return;
                }
                if (!HasPersistentRolePermission(authenticatedUser, RoleLevel.Admin)) context.Items[DashboardAuthService.IsAdministratorItemKey] = false;
            }

            if (hasRoleRestriction)
            {
                if (!IsUserInRequiredRole(context, access, RoleLevel.Admin)) context.Items[DashboardAuthService.IsAdministratorItemKey] = false;
                var requiredLevel = DetermineRequiredRoleLevel(relativePath, context.Request.Method);
                if (!IsUserInRequiredRole(context, access, requiredLevel))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{\"error\":\"Insufficient RuntimeLens dashboard role permissions.\"}", context.RequestAborted).ConfigureAwait(false);
                    return;
                }
            }

            await _next(context).ConfigureAwait(false);
            return;
        }

        // 3. Classic Basic Authentication (used with InMemory storage or standalone middleware tests)
        if (hasBasicAuth)
        {
            if (!hasPolicy && !hasRoleRestriction && DashboardAuthService.UsesDefaultPassword(_options.Authentication, _environment))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(
                    "{\"error\":\"RuntimeLens Dashboard is locked: set DashboardOptions.Authentication.Password to a password of your own. The default is only accepted in the Development environment.\"}",
                    context.RequestAborted).ConfigureAwait(false);
                return;
            }

            var hasCredentials = TryReadBasicCredentials(context, out var username, out var password);
            if (hasCredentials && await RefuseAfterTooManyFailuresAsync(context).ConfigureAwait(false)) return;

            if (hasCredentials && IsConfiguredAccount(context, username, password))
            {
                if (!hasPolicy && !hasRoleRestriction)
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }
            }
            else if (!hasPolicy && !hasRoleRestriction)
            {
                if (hasCredentials) await RecordFailureAsync(context, username).ConfigureAwait(false);
                WriteUnauthorizedBasic(context);
                await context.Response.WriteAsync("Unauthorized", context.RequestAborted).ConfigureAwait(false);
                return;
            }
        }

        // 4. ASP.NET Core Authorization Policy if configured
        if (hasPolicy)
        {
            if (_authorizationService is null || context.User?.Identity?.IsAuthenticated != true)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            var authResult = await _authorizationService.AuthorizeAsync(context.User, null, access.AuthorizationPolicy!).ConfigureAwait(false);
            if (!authResult.Succeeded)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }

        // 5. Role-Based Access Control (Viewer / Operator / Admin)
        if (hasRoleRestriction)
        {
            if (context.User?.Identity?.IsAuthenticated != true)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (!IsUserInRequiredRole(context, access, RoleLevel.Admin)) context.Items[DashboardAuthService.IsAdministratorItemKey] = false;
            var requiredLevel = DetermineRequiredRoleLevel(relativePath, context.Request.Method);
            if (!IsUserInRequiredRole(context, access, requiredLevel))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"error\":\"Insufficient RuntimeLens dashboard role permissions.\"}", context.RequestAborted).ConfigureAwait(false);
                return;
            }
        }

        await _next(context).ConfigureAwait(false);
    }

    private static bool TryReadBasicCredentials(HttpContext context, out string username, out string password)
    {
        username = password = string.Empty;
        if (!AuthenticationHeaderValue.TryParse(context.Request.Headers["Authorization"], out var header) ||
            !"Basic".Equals(header.Scheme, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(header.Parameter))
        {
            return false;
        }

        try
        {
            var credentials = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter)).Split(':', 2);
            if (credentials.Length != 2) return false;
            (username, password) = (credentials[0], credentials[1]);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private bool IsConfiguredAccount(HttpContext context, string username, string password)
    {
        // Both parts are always compared, so the duration does not tell which one is wrong.
        var isUser = FixedTimeHashEquals(username, _options.Authentication.Username);
        var isPassword = FixedTimeHashEquals(password, _options.Authentication.Password);
        if (!isUser || !isPassword) return false;

        if (context.User?.Identity?.IsAuthenticated != true)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, username)], authenticationType: "Basic"));
        }
        return true;
    }

    /// <summary>
    /// Stops guessing. Correct credentials are refused as well while the limit is reached, otherwise guessing would go on unhindered.
    /// </summary>
    private async Task<bool> RefuseAfterTooManyFailuresAsync(HttpContext context)
    {
        if (!_failureLimiter.IsExhausted(GetClientKey(context))) return false;

        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers["Retry-After"] = "60";
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync("{\"error\":\"Too many failed sign-in attempts. Please wait a minute and try again.\"}", context.RequestAborted).ConfigureAwait(false);
        return true;
    }

    private async Task RecordFailureAsync(HttpContext context, string username)
    {
        _failureLimiter.Allow(GetClientKey(context));
        if (_authService is null) return;
        await _authService.RecordAuditAsync(context, "LoginFailed", username, "Invalid Basic authentication credentials", success: false, usernameOverride: username).ConfigureAwait(false);
    }

    private static string GetClientKey(HttpContext context) => "basic:" + (context.Connection.RemoteIpAddress?.ToString() ?? "local");

    private static void WriteUnauthorizedBasic(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers["WWW-Authenticate"] = "Basic realm=\"RuntimeLens Dashboard\", charset=\"UTF-8\"";
    }

    private enum RoleLevel { Viewer, Operator, Admin }

    private static RoleLevel DetermineRequiredRoleLevel(string relativePath, string method)
    {
        if (relativePath.Equals("/api/users", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("/api/users/", StringComparison.OrdinalIgnoreCase) ||
            relativePath.Equals("/api/audit", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("/api/alerts/notifications", StringComparison.OrdinalIgnoreCase))
        {
            return RoleLevel.Admin;
        }

        if (HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method))
        {
            if (relativePath.Equals("/api/auth/profile", StringComparison.OrdinalIgnoreCase))
                return RoleLevel.Viewer;

            if (relativePath.StartsWith("/api/dashboards/query", StringComparison.OrdinalIgnoreCase))
                return RoleLevel.Viewer;

            if (relativePath.Contains("/acknowledge", StringComparison.OrdinalIgnoreCase))
                return RoleLevel.Operator;

            return RoleLevel.Admin;
        }

        if (relativePath.StartsWith("/api/export/", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("/api/logs/export/", StringComparison.OrdinalIgnoreCase))
        {
            return RoleLevel.Operator;
        }

        return RoleLevel.Viewer;
    }

    private static bool HasPersistentRolePermission(DashboardUser user, RoleLevel required)
    {
        if (user.IsRoot || user.Role == DashboardUserRole.Admin) return true;
        if (required == RoleLevel.Operator) return user.Role == DashboardUserRole.Operator;
        if (required == RoleLevel.Viewer) return user.Role == DashboardUserRole.Viewer || user.Role == DashboardUserRole.Operator;
        return false;
    }

    private static bool IsUserInRequiredRole(HttpContext context, DashboardAccessOptions access, RoleLevel required)
    {
        var user = context.User;
        bool inAdmin = access.AdminRoles.Any(r => user.IsInRole(r));
        if (inAdmin) return true;

        bool inOperator = access.OperatorRoles.Any(r => user.IsInRole(r));
        if (required == RoleLevel.Operator) return inOperator;

        bool inViewer = access.ViewerRoles.Any(r => user.IsInRole(r));
        if (required == RoleLevel.Viewer) return inViewer || inOperator;

        return false;
    }

    private static bool IsPublicDashboardPath(string relativePath)
        => relativePath.StartsWith("/public/", StringComparison.OrdinalIgnoreCase) ||
           relativePath.StartsWith("/api/public/", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuthEndpointPath(string relativePath)
        => relativePath.Equals("/api/auth/altcha", StringComparison.OrdinalIgnoreCase) ||
           relativePath.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase) ||
           relativePath.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase) ||
           relativePath.Equals("/api/auth/me", StringComparison.OrdinalIgnoreCase);

    private static bool FixedTimeHashEquals(string left, string right)
    {
        // Hashing equalizes lengths before fixed-time comparison to avoid length side-channel leakage
        var leftHash = SHA256.HashData(Encoding.UTF8.GetBytes(left ?? string.Empty));
        var rightHash = SHA256.HashData(Encoding.UTF8.GetBytes(right ?? string.Empty));
        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }
}
