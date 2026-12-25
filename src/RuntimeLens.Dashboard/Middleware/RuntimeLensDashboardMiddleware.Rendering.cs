using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RuntimeLens.Dashboard.Localization;

namespace RuntimeLens.Dashboard.Middleware;

// Embedded assets and the HTML shell.
public sealed partial class RuntimeLensDashboardMiddleware
{
    // Styles are set inline by the chart library, scripts are only loaded from the embedded files.
    private const string PageContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; connect-src 'self'; font-src 'self'; " +
        "worker-src 'self' blob:; object-src 'none'; base-uri 'none'; form-action 'self'";

    private async Task WriteAssetAsync(HttpContext context, DashboardAsset asset)
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Vary"] = "Accept-Encoding";
        headers["ETag"] = asset.ETag;

        // An address with the hash of this version never changes its content. During an update, the hash can belong to another version,
        // whose content must not be stored under it.
        headers["Cache-Control"] = context.Request.Query["v"] == _assets.Version ? "public, max-age=31536000, immutable" : "public, no-cache";
        if (context.Request.Headers["If-None-Match"].ToString().Contains(asset.ETag, StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        var (content, encoding) = asset.GetRepresentation(context.Request.Headers["Accept-Encoding"].ToString());
        if (encoding != null) headers["Content-Encoding"] = encoding;
        context.Response.ContentType = asset.ContentType;
        context.Response.ContentLength = content.Length;
        await context.Response.Body.WriteAsync(content, context.RequestAborted).ConfigureAwait(false);
    }

    private Task WriteHtmlAsync(HttpContext context, string? publicToken, bool loginMode, object? currentUser)
    {
        var publicMode = publicToken != null;
        var language = _defaultLanguage;
        var direction = DashboardLocalization.IsRtl(language) ? "rtl" : "ltr";
        var theme = string.Equals(_options.DefaultTheme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        var userManagement = _authService.IsUserManagementActive;

        // The application may run below a virtual directory, which only the current request knows.
        var basePath = context.Request.PathBase.Value + _routePrefix;

        var config = SerializeForHtml(new
        {
            routePrefix = basePath,
            defaultLanguage = language,
            defaultDir = direction,
            defaultTheme = theme,
            defaultTimeRange = ResolveDefaultRange(),
            useUtcTimestamp = _options.UseUtcTimestamp,
            basicAuthEnabled = !publicMode && _options.Authentication.Enabled,
            userManagementEnabled = userManagement,
            loginMode = loginMode && !publicMode,
            altchaRequired = userManagement && _options.Authentication.RequireAltcha,
            currentUser = publicMode || loginMode ? null : currentUser,
            publicDashboardsEnabled = _options.PublicDashboards.Enabled,
            publicMode,
            publicToken = publicToken ?? string.Empty,
            slowThresholdMs = _runtimeOptions.Filters.SlowRequestThresholdMs,
            iconUrl = $"{basePath}/assets/icon.png?v={_assets.Version}",
            supportedLanguages = _languages
        });

        var html = _assets.Html
            .Replace("{{LANGUAGE}}", language, StringComparison.Ordinal)
            .Replace("{{DIRECTION}}", direction, StringComparison.Ordinal)
            .Replace("{{THEME}}", theme, StringComparison.Ordinal)
            .Replace("{{TITLE}}", WebUtility.HtmlEncode(DashboardLocalization.GetAll(language)["AppTitle"]), StringComparison.Ordinal)
            .Replace("{{ROUTE_PREFIX}}", WebUtility.HtmlEncode(basePath), StringComparison.Ordinal)
            .Replace("{{ASSET_VERSION}}", _assets.Version, StringComparison.Ordinal)
            .Replace("{{CONFIG_JSON}}", config, StringComparison.Ordinal);

        context.Response.ContentType = "text/html; charset=utf-8";
        return context.Response.WriteAsync(html, context.RequestAborted);
    }

    private string ResolveDefaultRange()
    {
        var range = string.IsNullOrWhiteSpace(_options.DefaultTimeRange) ? "15m" : _options.DefaultTimeRange.Trim().ToLowerInvariant();
        return range == "all" || ResolveRelativeRangeUtc(range, DateTime.UtcNow).FromUtc.HasValue ? range : "15m";
    }

    /// <summary>The default encoder escapes angle brackets, so the result cannot end the surrounding script element.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Serializes the fixed boot configuration.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Serializes the fixed boot configuration.")]
    private static string SerializeForHtml<T>(T value) => JsonSerializer.Serialize(value, ApiJsonOptions);
}
