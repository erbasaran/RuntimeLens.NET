using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RuntimeLens.Dashboard.Authentication;
using RuntimeLens.Dashboard.Localization;
using RuntimeLens.Dashboard.Middleware;
using RuntimeLens.Dashboard.Options;
using RuntimeLens.Dashboard.Security;
using RuntimeLens.Dashboard.Services;
using RuntimeLens.Options;

namespace RuntimeLens.Dashboard.Extensions;

public static class DashboardExtensions
{
    /// <summary>
    /// Adds RuntimeLens Dashboard services, options, widget query engine, and security controls to DI.
    /// Automatically synchronizes FilterOptions.DashboardRoutePrefix with DashboardOptions.RoutePrefix.
    /// </summary>
    public static IServiceCollection AddRuntimeLensDashboard(this IServiceCollection services, Action<DashboardOptions>? configureOptions = null)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));

        var captured = new DashboardOptions();
        configureOptions?.Invoke(captured);
        DashboardLocalization.SelectLanguages(captured.Languages); // Reports a misspelled language where it is configured

        services.Configure<DashboardOptions>(opts =>
        {
            opts.RoutePrefix = captured.RoutePrefix;
            opts.Languages = captured.Languages;
            opts.DefaultLanguage = captured.DefaultLanguage;
            opts.DefaultTheme = captured.DefaultTheme;
            opts.DefaultTimeRange = captured.DefaultTimeRange;
            opts.UseUtcTimestamp = captured.UseUtcTimestamp;

            opts.Authentication.Enabled = captured.Authentication.Enabled;
            opts.Authentication.Username = captured.Authentication.Username;
            opts.Authentication.Password = captured.Authentication.Password;
            opts.Authentication.SessionTimeoutHours = captured.Authentication.SessionTimeoutHours;
            opts.Authentication.SessionSigningKey = captured.Authentication.SessionSigningKey;
            opts.Authentication.RequireAltcha = captured.Authentication.RequireAltcha;
            opts.Authentication.AltchaMaxNumber = captured.Authentication.AltchaMaxNumber;
            opts.Authentication.LoginRateLimitPerMinute = captured.Authentication.LoginRateLimitPerMinute;
            opts.Authentication.AltchaRateLimitPerMinute = captured.Authentication.AltchaRateLimitPerMinute;

            opts.Access.AllowAnonymousInDevelopment = captured.Access.AllowAnonymousInDevelopment;
            opts.Access.AllowAnonymousInProduction = captured.Access.AllowAnonymousInProduction;
            opts.Access.AuthorizationPolicy = captured.Access.AuthorizationPolicy;
            opts.Access.RequireCsrfHeader = captured.Access.RequireCsrfHeader;
            opts.Access.RateLimitRequestsPerMinute = captured.Access.RateLimitRequestsPerMinute;

            foreach (var r in captured.Access.ViewerRoles) opts.Access.ViewerRoles.Add(r);
            foreach (var r in captured.Access.OperatorRoles) opts.Access.OperatorRoles.Add(r);
            foreach (var r in captured.Access.AdminRoles) opts.Access.AdminRoles.Add(r);

            opts.PublicDashboards.Enabled = captured.PublicDashboards.Enabled;
            opts.PublicDashboards.RateLimitRequestsPerMinute = captured.PublicDashboards.RateLimitRequestsPerMinute;
            opts.PublicDashboards.CacheDurationSeconds = captured.PublicDashboards.CacheDurationSeconds;
            opts.PublicDashboards.MaxAllowedTimeRange = captured.PublicDashboards.MaxAllowedTimeRange;
            opts.PublicDashboards.AllowIframeEmbedding = captured.PublicDashboards.AllowIframeEmbedding;
        });

        // Automatically sync dashboard prefix into RuntimeLens filter options to prevent self-profiling
        services.Configure<RuntimeLensOptions>(opts =>
        {
            if (!string.IsNullOrWhiteSpace(captured.RoutePrefix))
            {
                opts.Filters.DashboardRoutePrefix = captured.RoutePrefix;
            }
        });

        // Keeps users signed in when the application restarts. Keys configured by the application are used as they are.
        if (captured.Authentication.Enabled && string.IsNullOrWhiteSpace(captured.Authentication.SessionSigningKey))
        {
            services.AddDataProtection();
        }

        services.TryAddSingleton<WidgetQueryEngine>();
        services.TryAddSingleton(_ => new DashboardRateLimiter(captured.Access.RateLimitRequestsPerMinute));
        services.TryAddSingleton<DashboardAuthService>();

        return services;
    }

    /// <summary>
    /// Maps and enables RuntimeLens Dashboard access control and UI/API middleware on the configured route prefix.
    /// </summary>
    public static IApplicationBuilder UseRuntimeLensDashboard(this IApplicationBuilder app)
    {
        if (app is null) throw new ArgumentNullException(nameof(app));

        app.UseMiddleware<DashboardBasicAuthMiddleware>();
        app.UseMiddleware<RuntimeLensDashboardMiddleware>();

        return app;
    }
}
