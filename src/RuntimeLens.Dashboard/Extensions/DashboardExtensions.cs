using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RuntimeLens.Dashboard.Authentication;
using RuntimeLens.Dashboard.Middleware;
using RuntimeLens.Dashboard.Options;

namespace RuntimeLens.Dashboard.Extensions;

public static class DashboardExtensions
{
    /// <summary>
    /// Adds RuntimeLens Dashboard services and options to DI.
    /// </summary>
    public static IServiceCollection AddRuntimeLensDashboard(this IServiceCollection services, Action<DashboardOptions>? configureOptions = null)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));

        var options = new DashboardOptions();
        configureOptions?.Invoke(options);

        services.Configure<DashboardOptions>(opts =>
        {
            opts.RoutePrefix = options.RoutePrefix;
            opts.DefaultLanguage = options.DefaultLanguage;
            opts.DefaultTheme = options.DefaultTheme;
            opts.UseUtcTimestamp = options.UseUtcTimestamp;
            opts.Authentication.Enabled = options.Authentication.Enabled;
            opts.Authentication.Username = options.Authentication.Username;
            opts.Authentication.Password = options.Authentication.Password;
        });

        return services;
    }

    /// <summary>
    /// Maps and enables RuntimeLens Dashboard middleware on the configured route prefix.
    /// </summary>
    public static IApplicationBuilder UseRuntimeLensDashboard(this IApplicationBuilder app)
    {
        if (app is null) throw new ArgumentNullException(nameof(app));

        // Register basic authentication middleware if enabled
        app.UseMiddleware<DashboardBasicAuthMiddleware>();

        // Register dashboard UI & API middleware
        app.UseMiddleware<RuntimeLensDashboardMiddleware>();

        return app;
    }
}
