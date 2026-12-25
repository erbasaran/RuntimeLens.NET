using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Dashboard.Security;

namespace RuntimeLens.Dashboard.Middleware;

// Custom dashboard endpoints.
public sealed partial class RuntimeLensDashboardMiddleware
{
    private sealed class DashboardShareRequest
    {
        public bool Enabled { get; set; }
        public int? ExpiresInHours { get; set; }
        public string? MaxTimeRange { get; set; }
        public bool? AllowTimeRangeSelection { get; set; }
        public bool RotateToken { get; set; }
    }

    private async Task HandleGetDashboardsApiAsync(HttpContext context)
    {
        var dashboards = await _store.GetDashboardsAsync(context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, dashboards.Select(d => HideShareToken(context, d))).ConfigureAwait(false);
    }

    private async Task HandleGetDashboardByIdApiAsync(HttpContext context, string id)
    {
        var dash = await _store.GetDashboardByIdAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (dash is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        await WriteJsonAsync(context, HideShareToken(context, dash)).ConfigureAwait(false);
    }

    /// <summary>The token opens the dashboard without signing in, so only those who may share dashboards receive it.</summary>
    private static DashboardDefinition HideShareToken(HttpContext context, DashboardDefinition dashboard)
    {
        if (dashboard.PublicToken is null || DashboardAuthService.IsAdministrator(context)) return dashboard;

        // The store may hand out its own object.
        return new DashboardDefinition
        {
            Id = dashboard.Id,
            SchemaVersion = dashboard.SchemaVersion,
            Name = dashboard.Name,
            Description = dashboard.Description,
            SortOrder = dashboard.SortOrder,
            IsDefault = dashboard.IsDefault,
            CreatedAtUtc = dashboard.CreatedAtUtc,
            UpdatedAtUtc = dashboard.UpdatedAtUtc,
            IsPublic = dashboard.IsPublic,
            PublicExpiresAtUtc = dashboard.PublicExpiresAtUtc,
            PublicMaxTimeRange = dashboard.PublicMaxTimeRange,
            PublicAllowTimeRangeSelection = dashboard.PublicAllowTimeRangeSelection,
            Widgets = dashboard.Widgets
        };
    }

    private async Task HandleSaveDashboardApiAsync(HttpContext context, string? routeId)
    {
        DashboardDefinition? dashboard;
        try
        {
            dashboard = await ReadJsonAsync<DashboardDefinition>(context).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid dashboard JSON payload.").ConfigureAwait(false);
            return;
        }

        if (dashboard is null || string.IsNullOrWhiteSpace(dashboard.Name))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Dashboard name is required.").ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(routeId)) dashboard.Id = routeId!;
        if (string.IsNullOrWhiteSpace(dashboard.Id)) dashboard.Id = Guid.NewGuid().ToString("N");
        if (dashboard.SchemaVersion <= 0) dashboard.SchemaVersion = 1;
        if (dashboard.Widgets.Count > 50)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "A dashboard can contain at most 50 widgets.").ConfigureAwait(false);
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
            dashboard.PublicServices = existing.PublicServices;
            dashboard.CreatedAtUtc = existing.CreatedAtUtc;
        }
        else
        {
            dashboard.IsPublic = false;
            dashboard.PublicToken = null;
            dashboard.PublicExpiresAtUtc = null;
            dashboard.PublicServices = null;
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

    private async Task HandleConfigureDashboardShareAsync(HttpContext context, string dashboardId)
    {
        if (!_options.PublicDashboards.Enabled)
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Public dashboard sharing is disabled by server configuration.").ConfigureAwait(false);
            return;
        }

        var dash = await _store.GetDashboardByIdAsync(dashboardId, context.RequestAborted).ConfigureAwait(false);
        if (dash is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "Dashboard not found.").ConfigureAwait(false);
            return;
        }

        DashboardShareRequest? req;
        try
        {
            req = await ReadJsonAsync<DashboardShareRequest>(context).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid share configuration JSON.").ConfigureAwait(false);
            return;
        }

        req ??= new DashboardShareRequest();

        if (!req.Enabled)
        {
            dash.IsPublic = false;
            dash.PublicToken = null;
            dash.PublicExpiresAtUtc = null;
            dash.PublicServices = null;
        }
        else
        {
            dash.IsPublic = true;
            dash.PublicServices = DashboardAuthService.GetAllowedServices(context.User)?.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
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

        var hiddenSensitive = dash.Widgets.Count(w => !IsPublicSafeDataSource(w.DataSource));

        await WriteJsonAsync(context, new
        {
            id = dash.Id,
            isPublic = dash.IsPublic,
            publicToken = dash.PublicToken,
            publicPath = dash.IsPublic && !string.IsNullOrEmpty(dash.PublicToken) ? $"{context.Request.PathBase}{_routePrefix}/public/{dash.PublicToken}" : null,
            publicExpiresAtUtc = dash.PublicExpiresAtUtc,
            publicMaxTimeRange = dash.PublicMaxTimeRange,
            publicAllowTimeRangeSelection = dash.PublicAllowTimeRangeSelection,
            hiddenSensitiveWidgetCount = hiddenSensitive
        }).ConfigureAwait(false);
    }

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

    private async Task HandleDashboardWidgetQueryAsync(HttpContext context)
    {
        WidgetQueryRequest? request;
        try
        {
            request = await ReadJsonAsync<WidgetQueryRequest>(context).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid widget query payload.").ConfigureAwait(false);
            return;
        }

        request ??= new WidgetQueryRequest();
        var allowedServices = DashboardAuthService.GetAllowedServices(context.User);
        if (allowedServices != null && !string.IsNullOrWhiteSpace(request.ServiceName) && !allowedServices.Contains(request.ServiceName.Trim()))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Access to the requested service is not permitted for your account.").ConfigureAwait(false);
            return;
        }

        var result = await _widgetEngine.ExecuteAsync(request, context.RequestAborted, allowedServices).ConfigureAwait(false);
        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }
}
