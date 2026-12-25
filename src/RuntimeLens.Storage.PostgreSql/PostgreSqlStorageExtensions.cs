using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Options;
using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.PostgreSql;

/// <summary>
/// Registers PostgreSQL as the storage of RuntimeLens.
/// </summary>
public static class PostgreSqlStorageExtensions
{
    /// <summary>
    /// Persists telemetry, dashboards, users, and settings in PostgreSQL. Missing tables are created on first use.
    /// </summary>
    public static IServiceCollection AddRuntimeLensPostgreSqlStorage(this IServiceCollection services, string connectionString)
        => services.AddRuntimeLensPostgreSqlStorage(options => options.ConnectionString = connectionString);

    /// <inheritdoc cref="AddRuntimeLensPostgreSqlStorage(IServiceCollection, string)" />
    public static IServiceCollection AddRuntimeLensPostgreSqlStorage(this IServiceCollection services, Action<PostgreSqlStorageOptions> configure)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));
        if (configure is null) throw new ArgumentNullException(nameof(configure));

        services.Configure(configure);
        services.PostConfigure<RuntimeLensOptions>(static options => RelationalStorageRegistration.Configure(options, RuntimeLensStorageProvider.PostgreSql));

        services.RemoveAll<IStorageProvider>();
        services.RemoveAll<IRuntimeLensStore>();
        services.TryAddSingleton(static provider => new PostgreSqlStorageProvider(provider.GetRequiredService<IOptions<PostgreSqlStorageOptions>>().Value));
        services.AddSingleton<IRuntimeLensStore>(static provider => provider.GetRequiredService<PostgreSqlStorageProvider>());
        services.AddSingleton<IStorageProvider>(static provider => provider.GetRequiredService<PostgreSqlStorageProvider>());
        return services;
    }
}
