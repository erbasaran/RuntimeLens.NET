using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Analysis;
using RuntimeLens.AspNetCore.Background;
using RuntimeLens.AspNetCore.Filters;
using RuntimeLens.AspNetCore.Middleware;
using RuntimeLens.Collectors;
using RuntimeLens.Metrics;
using RuntimeLens.Options;
using RuntimeLens.Security;
using RuntimeLens.Storage;

namespace RuntimeLens.AspNetCore.Extensions;

public static class RuntimeLensServiceCollectionExtensions
{
    /// <summary>
    /// Adds RuntimeLens observability, APM, structured logging, metrics, and diagnostics services to DI.
    /// </summary>
    public static IServiceCollection AddRuntimeLens(this IServiceCollection services, Action<RuntimeLensOptions>? configureOptions = null)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));

        var defaultServiceName = Assembly.GetEntryAssembly()?.GetName().Name ?? "RuntimeLensApp";
        var defaultEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
            ?? "Production";

        services.AddOptions<RuntimeLensOptions>()
            .Configure(opts =>
            {
                opts.ServiceName = defaultServiceName;
                opts.Environment = defaultEnv;
                opts.InstanceId = Environment.MachineName;
                configureOptions?.Invoke(opts);
            });

        services.TryAddSingleton<IDataMasker>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<RuntimeLensOptions>>().Value;
            return new SensitiveDataMasker(opts.Masking);
        });

        services.TryAddSingleton<AlertNotificationDispatcher>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<RuntimeLensOptions>>().Value;
            var store = sp.GetRequiredService<IRuntimeLensStore>();
            return new AlertNotificationDispatcher(opts, store);
        });

        services.AddSingleton<INotificationProvider>(sp => sp.GetRequiredService<AlertNotificationDispatcher>());

        services.TryAddSingleton<IRuntimeAnalysisEngine>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<RuntimeLensOptions>>().Value;
            var engine = new RuntimeAnalysisEngine(opts);

            foreach (var rule in sp.GetServices<IDiagnosticRule>())
                engine.RegisterRule(rule);
            foreach (var alertRule in sp.GetServices<IAlertRule>())
                engine.RegisterAlertRule(alertRule);
            foreach (var provider in sp.GetServices<INotificationProvider>())
                engine.RegisterNotificationProvider(provider);

            return engine;
        });

        // Register unified IRuntimeLensStore & backward-compatible IStorageProvider without circular resolution
        var hasCustomStorageProvider = services.Any(sd => sd.ServiceType == typeof(IStorageProvider));
        if (hasCustomStorageProvider)
        {
            services.TryAddSingleton<IRuntimeLensStore>(sp =>
            {
                var custom = sp.GetRequiredService<IStorageProvider>();
                if (custom is IRuntimeLensStore fullStore) return fullStore;
                var opts = sp.GetRequiredService<IOptions<RuntimeLensOptions>>().Value;
                return new StorageProviderAdapter(custom, opts.Storage, opts.Retention);
            });
        }
        else
        {
            services.TryAddSingleton<IRuntimeLensStore>(sp =>
            {
                var opts = sp.GetRequiredService<IOptions<RuntimeLensOptions>>().Value;
                return opts.Storage.Mode == StorageMode.File || opts.Storage.Provider == RuntimeLensStorageProvider.JsonLines
                    ? new JsonLinesStorageProvider(opts.Storage, opts.Retention)
                    : new InMemoryStorageProvider(opts.Storage, opts.Retention);
            });

            services.TryAddSingleton<IStorageProvider>(sp => sp.GetRequiredService<IRuntimeLensStore>());
        }

        services.TryAddSingleton<RuntimeMetricsCollector>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<RuntimeLensOptions>>().Value;
            return new RuntimeMetricsCollector(opts);
        });

        services.TryAddSingleton<RuntimeLensEngine>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<RuntimeLensOptions>>();
            var store = sp.GetRequiredService<IRuntimeLensStore>();
            var analysis = sp.GetRequiredService<IRuntimeAnalysisEngine>();
            var masker = sp.GetRequiredService<IDataMasker>();
            var samplingStrategy = sp.GetService<ISamplingStrategy>();
            var filters = sp.GetServices<IRuntimeLensFilter>();
            var plugins = sp.GetServices<IPlugin>();

            return new RuntimeLensEngine(
                opts,
                storageProvider: store,
                analysisEngine: analysis,
                metricsRegistry: null,
                dataMasker: masker,
                samplingStrategy: samplingStrategy,
                filters: filters,
                plugins: plugins);
        });

        services.TryAddSingleton<IRuntimeLens>(sp => sp.GetRequiredService<RuntimeLensEngine>());
        services.TryAddSingleton<IMetricsRegistry>(sp => sp.GetRequiredService<IRuntimeLens>().Metrics);

        services.TryAddSingleton<DiagnosticSourceListener>(sp =>
        {
            var engine = sp.GetRequiredService<IRuntimeLens>();
            var opts = sp.GetRequiredService<IOptions<RuntimeLensOptions>>();
            return new DiagnosticSourceListener(engine, opts);
        });

        services.AddHostedService<RuntimeLensBackgroundService>();

        // Register Action Filter for [ProfileMethod] attribute support
        services.Configure<MvcOptions>(mvcOpts =>
        {
            if (!mvcOpts.Filters.Any(f => f is TypeFilterAttribute tfa && tfa.ImplementationType == typeof(ProfileMethodActionFilter)))
            {
                mvcOpts.Filters.Add<ProfileMethodActionFilter>();
            }
        });

        // Register structured ILoggerProvider integration
        services.AddSingleton<ILoggerProvider, RuntimeLensLoggerProvider>(sp =>
        {
            var engine = sp.GetRequiredService<IRuntimeLens>();
            return new RuntimeLensLoggerProvider(engine);
        });

        return services;
    }

    /// <summary>
    /// Enables RuntimeLens HTTP APM middleware in the ASP.NET Core request pipeline.
    /// </summary>
    public static IApplicationBuilder UseRuntimeLens(this IApplicationBuilder app)
    {
        if (app is null) throw new ArgumentNullException(nameof(app));
        return app.UseMiddleware<RuntimeLensMiddleware>();
    }
}
