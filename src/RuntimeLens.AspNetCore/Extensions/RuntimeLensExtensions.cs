using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.AspNetCore.Background;
using RuntimeLens.AspNetCore.Filters;
using RuntimeLens.AspNetCore.Middleware;
using RuntimeLens.Collectors;
using RuntimeLens.Options;
using RuntimeLens.Storage;

namespace RuntimeLens.AspNetCore.Extensions;

public static class RuntimeLensServiceCollectionExtensions
{
    /// <summary>
    /// Adds RuntimeLens runtime diagnostics and observability services to the DI container.
    /// </summary>
    public static IServiceCollection AddRuntimeLens(this IServiceCollection services, Action<RuntimeLensOptions>? configureOptions = null)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));

        var options = new RuntimeLensOptions();
        configureOptions?.Invoke(options);

        services.Configure<RuntimeLensOptions>(opts =>
        {
            opts.EnableDashboard = options.EnableDashboard;
            opts.EnableSqlTracking = options.EnableSqlTracking;
            opts.EnableHttpTracking = options.EnableHttpTracking;
            opts.EnableRedisTracking = options.EnableRedisTracking;
            opts.EnableMemoryTracking = options.EnableMemoryTracking;
            opts.EnableGcTracking = options.EnableGcTracking;
            opts.Sampling.Rate = options.Sampling.Rate;
            opts.Storage.Mode = options.Storage.Mode;
            opts.Storage.MaxSnapshotsInMemory = options.Storage.MaxSnapshotsInMemory;
            opts.Storage.FilePath = options.Storage.FilePath;
            opts.Storage.AutoFlushIntervalMs = options.Storage.AutoFlushIntervalMs;
            opts.Filters.SlowRequestThresholdMs = options.Filters.SlowRequestThresholdMs;
            opts.Filters.TrackDashboardRequests = options.Filters.TrackDashboardRequests;
            opts.Filters.DashboardRoutePrefix = options.Filters.DashboardRoutePrefix;

            foreach (var ns in options.Filters.IgnoredNamespaces) opts.Filters.IgnoreNamespace(ns);
            foreach (var path in options.Filters.IgnoredPaths) opts.Filters.IgnorePath(path);
        });

        services.TryAddSingleton<IStorageProvider>(sp =>
        {
            var opts = sp.GetService<IOptions<RuntimeLensOptions>>()?.Value.Storage ?? options.Storage;
            return opts.Mode == StorageMode.File
                ? new FileStorageProvider(opts)
                : new InMemoryStorageProvider(opts);
        });

        services.TryAddSingleton<IRuntimeLens, RuntimeLensEngine>();
        services.AddHostedService<RuntimeLensBackgroundService>();

        // Register Action Filter for [ProfileMethod] attribute support
        services.Configure<MvcOptions>(mvcOpts =>
        {
            mvcOpts.Filters.Add<ProfileMethodActionFilter>();
        });

        // Register ILogger integration provider
        services.AddSingleton<ILoggerProvider, RuntimeLensLoggerProvider>(sp =>
        {
            var engine = sp.GetRequiredService<IRuntimeLens>();
            return new RuntimeLensLoggerProvider(engine);
        });

        return services;
    }

    /// <summary>
    /// Enables RuntimeLens HTTP middleware in the application processing pipeline.
    /// </summary>
    public static IApplicationBuilder UseRuntimeLens(this IApplicationBuilder app)
    {
        if (app is null) throw new ArgumentNullException(nameof(app));

        // Start diagnostic source listener
        var engine = app.ApplicationServices.GetRequiredService<IRuntimeLens>();
        var options = app.ApplicationServices.GetService<IOptions<RuntimeLensOptions>>();
        var listener = new DiagnosticSourceListener(engine, options);
        listener.Subscribe();

        return app.UseMiddleware<RuntimeLensMiddleware>();
    }
}
