using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Options;
using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.Oracle;

/// <summary>
/// Registers Oracle Database as the storage of RuntimeLens.
/// </summary>
public static class OracleStorageExtensions
{
    /// <summary>
    /// Persists telemetry, dashboards, users, and settings in Oracle Database. Missing tables are created on first use.
    /// </summary>
    public static IServiceCollection AddRuntimeLensOracleStorage(this IServiceCollection services, string connectionString)
        => services.AddRuntimeLensOracleStorage(options => options.ConnectionString = connectionString);

    /// <inheritdoc cref="AddRuntimeLensOracleStorage(IServiceCollection, string)" />
    public static IServiceCollection AddRuntimeLensOracleStorage(this IServiceCollection services, Action<OracleStorageOptions> configure)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));
        if (configure is null) throw new ArgumentNullException(nameof(configure));

        services.Configure(configure);
        services.PostConfigure<RuntimeLensOptions>(static options => RelationalStorageRegistration.Configure(options, RuntimeLensStorageProvider.Oracle));

        services.RemoveAll<IStorageProvider>();
        services.RemoveAll<IRuntimeLensStore>();
        services.TryAddSingleton(static provider => new OracleStorageProvider(provider.GetRequiredService<IOptions<OracleStorageOptions>>().Value));
        services.AddSingleton<IRuntimeLensStore>(static provider => provider.GetRequiredService<OracleStorageProvider>());
        services.AddSingleton<IStorageProvider>(static provider => provider.GetRequiredService<OracleStorageProvider>());
        return services;
    }
}
