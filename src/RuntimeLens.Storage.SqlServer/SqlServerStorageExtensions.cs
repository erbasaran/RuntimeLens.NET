using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Options;
using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.SqlServer;

/// <summary>
/// Registers SQL Server or Azure SQL as the storage of RuntimeLens.
/// </summary>
public static class SqlServerStorageExtensions
{
    /// <summary>
    /// Persists telemetry, dashboards, users, and settings in SQL Server or Azure SQL. Missing tables are created on first use.
    /// </summary>
    public static IServiceCollection AddRuntimeLensSqlServerStorage(this IServiceCollection services, string connectionString)
        => services.AddRuntimeLensSqlServerStorage(options => options.ConnectionString = connectionString);

    /// <inheritdoc cref="AddRuntimeLensSqlServerStorage(IServiceCollection, string)" />
    public static IServiceCollection AddRuntimeLensSqlServerStorage(this IServiceCollection services, Action<SqlServerStorageOptions> configure)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));
        if (configure is null) throw new ArgumentNullException(nameof(configure));

        services.Configure(configure);
        services.PostConfigure<RuntimeLensOptions>(static options => RelationalStorageRegistration.Configure(options, RuntimeLensStorageProvider.SqlServer));

        services.RemoveAll<IStorageProvider>();
        services.RemoveAll<IRuntimeLensStore>();
        services.TryAddSingleton(static provider => new SqlServerStorageProvider(provider.GetRequiredService<IOptions<SqlServerStorageOptions>>().Value));
        services.AddSingleton<IRuntimeLensStore>(static provider => provider.GetRequiredService<SqlServerStorageProvider>());
        services.AddSingleton<IStorageProvider>(static provider => provider.GetRequiredService<SqlServerStorageProvider>());
        return services;
    }
}
