using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Options;

namespace RuntimeLens.Storage.SQLite;

/// <summary>
/// Dependency Injection helpers for registering the embedded SQLite storage provider.
/// </summary>
public static class SqliteStorageServiceCollectionExtensions
{
    /// <summary>
    /// Configures RuntimeLens to persist traces, structured logs, metrics, runtime snapshots,
    /// alerts, hourly rollups, and custom dashboards in local WAL-mode (daily time-partitioned) SQLite storage.
    /// </summary>
    public static IServiceCollection AddRuntimeLensSqliteStorage(
        this IServiceCollection services,
        Action<SqliteStorageOptions>? configure = null)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));

        var sqliteOptions = new SqliteStorageOptions();
        configure?.Invoke(sqliteOptions);

        services.Configure<SqliteStorageOptions>(opts =>
        {
            opts.FilePath = sqliteOptions.FilePath;
            opts.EnableWalMode = sqliteOptions.EnableWalMode;
            opts.EnableTimePartitioning = sqliteOptions.EnableTimePartitioning;
            opts.EnablePayloadCompression = sqliteOptions.EnablePayloadCompression;
            opts.SlowThresholdMs = sqliteOptions.SlowThresholdMs;
            opts.BusyTimeoutMs = sqliteOptions.BusyTimeoutMs;
            opts.CacheSizeKb = sqliteOptions.CacheSizeKb;
            opts.MmapSizeBytes = sqliteOptions.MmapSizeBytes;
            opts.MaxDiskBytes = sqliteOptions.MaxDiskBytes;
        });

        services.Configure<RuntimeLensOptions>(opts =>
        {
            opts.Storage.Provider = RuntimeLensStorageProvider.Sqlite;
            if (!string.IsNullOrWhiteSpace(sqliteOptions.FilePath))
            {
                opts.Storage.SqliteFilePath = sqliteOptions.FilePath;
            }
        });

        // Replace default storage provider with SQLite provider cleanly
        services.RemoveAll<IStorageProvider>();
        services.RemoveAll<IRuntimeLensStore>();

        services.AddSingleton<SqliteStorageProvider>(sp =>
        {
            var opts = sp.GetService<IOptions<SqliteStorageOptions>>()?.Value ?? sqliteOptions;
            var rlOpts = sp.GetService<IOptions<RuntimeLensOptions>>()?.Value;
            if (rlOpts != null && Math.Abs(opts.SlowThresholdMs - 500.0) < 0.001)
            {
                opts.SlowThresholdMs = rlOpts.Filters.SlowRequestThresholdMs;
            }
            return new SqliteStorageProvider(opts);
        });

        services.AddSingleton<IRuntimeLensStore>(sp => sp.GetRequiredService<SqliteStorageProvider>());
        services.AddSingleton<IStorageProvider>(sp => sp.GetRequiredService<SqliteStorageProvider>());

        return services;
    }

    /// <summary>
    /// Shorthand helper configuring RuntimeLens SQLite storage using a database file path.
    /// </summary>
    public static IServiceCollection AddRuntimeLensSqliteStorage(this IServiceCollection services, string databaseFilePath)
    {
        return services.AddRuntimeLensSqliteStorage(opts =>
        {
            if (!string.IsNullOrWhiteSpace(databaseFilePath))
            {
                opts.FilePath = databaseFilePath;
            }
        });
    }
}
