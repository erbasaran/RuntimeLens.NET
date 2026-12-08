using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Tracing;

namespace RuntimeLens.Integrations.EntityFrameworkCore;

/// <summary>
/// Options controlling Entity Framework Core SQL &amp; transaction telemetry.
/// </summary>
public sealed class EfCoreInstrumentationOptions
{
    /// <summary>
    /// Threshold in milliseconds above which SQL commands are flagged as slow. Default: 300ms.
    /// </summary>
    public double SlowQueryThresholdMs { get; set; } = 300.0;

    /// <summary>
    /// Captures SQL command text (masked via IDataMasker; DbParameter values are never logged by default). Default: true.
    /// </summary>
    public bool CaptureCommandText { get; set; } = true;

    /// <summary>
    /// Tracks database transaction durations and commit/rollback status. Default: true.
    /// </summary>
    public bool TrackTransactions { get; set; } = true;

    /// <summary>
    /// Suppresses DiagnosticSourceListener SQL capture while EF Core interceptor executes to prevent duplicates. Default: true.
    /// </summary>
    public bool SuppressDiagnosticSourceDuplicates { get; set; } = true;
}

/// <summary>
/// EF Core <see cref="DbCommandInterceptor"/> capturing SQL duration, slow/failed queries,
/// database/provider metadata, trace correlation, and masked SQL statements without logging parameter values.
/// </summary>
public sealed class RuntimeLensDbCommandInterceptor : DbCommandInterceptor
{
    private readonly IRuntimeLens _engine;
    private readonly EfCoreInstrumentationOptions _options;
    private readonly ConcurrentDictionary<int, IDisposable> _suppressions = new();

    public RuntimeLensDbCommandInterceptor(IRuntimeLens engine, EfCoreInstrumentationOptions? options = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options ?? new EfCoreInstrumentationOptions();
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        BeginSuppression(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        BeginSuppression(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        RecordCommand(command, eventData, exception: null);
        return base.ReaderExecuted(command, eventData, result);
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        RecordCommand(command, eventData, exception: null);
        return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        BeginSuppression(command);
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        BeginSuppression(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        RecordCommand(command, eventData, exception: null);
        return base.NonQueryExecuted(command, eventData, result);
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        RecordCommand(command, eventData, exception: null);
        return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        BeginSuppression(command);
        return base.ScalarExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        BeginSuppression(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        RecordCommand(command, eventData, exception: null);
        return base.ScalarExecuted(command, eventData, result);
    }

    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        RecordCommand(command, eventData, exception: null);
        return base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        RecordCommand(command, eventData, eventData.Exception);
        base.CommandFailed(command, eventData);
    }

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        RecordCommand(command, eventData, eventData.Exception);
        return base.CommandFailedAsync(command, eventData, cancellationToken);
    }

    private void BeginSuppression(DbCommand command)
    {
        if (!_options.SuppressDiagnosticSourceDuplicates) return;
        var key = RuntimeHelpers.GetHashCode(command);
        if (_suppressions.Count > 2048) _suppressions.Clear();
        _suppressions[key] = RuntimeLensActivityContext.SuppressSqlDiagnosticListener();
    }

    private void EndSuppression(DbCommand command)
    {
        var key = RuntimeHelpers.GetHashCode(command);
        if (_suppressions.TryRemove(key, out var disp))
        {
            disp.Dispose();
        }
    }

    private void RecordCommand(DbCommand command, CommandEndEventData eventData, Exception? exception)
    {
        try
        {
            EndSuppression(command);

            var coreEngine = _engine as RuntimeLensEngine;
            if (coreEngine != null && !coreEngine.Options.EnableSqlTracking)
                return;

            var durationMs = Math.Max(0.0, eventData.Duration.TotalMilliseconds);
            var startUtc = eventData.StartTime.UtcDateTime;
            var database = command.Connection?.Database ?? string.Empty;
            var dataSource = command.Connection?.DataSource ?? string.Empty;
            var provider = eventData.Context?.Database.ProviderName ?? command.GetType().Namespace ?? "EntityFrameworkCore";

            // Never log DbParameter values; mask SQL literals via IDataMasker
            var rawSql = _options.CaptureCommandText ? (command.CommandText ?? string.Empty) : "[SQL capture disabled]";
            var maskedSql = coreEngine != null ? coreEngine.Masker.MaskSql(rawSql) : rawSql;
            var opName = string.IsNullOrEmpty(database) ? "EF Core SQL" : $"EF Core SQL ({database})";

            using var scope = coreEngine != null
                ? coreEngine.StartInternalScope(opName, "SQL", startUtc)
                : _engine.StartScope(opName, "SQL");

            scope.AddTag("db.system", provider);
            scope.AddTag("db.name", database);
            scope.AddTag("db.statement", maskedSql);
            scope.AddTag("dependency.type", "SQL");
            if (durationMs >= _options.SlowQueryThresholdMs) scope.AddTag("db.slow", "true");
            if (exception != null) scope.TrackException(exception);

            if (scope is RuntimeLensScope rlScope)
            {
                rlScope.SetExplicitDuration(durationMs);
                rlScope.SetSqlDetails(new SqlDiagnosticInfo
                {
                    CommandText = maskedSql,
                    CommandType = command.CommandType.ToString(),
                    DataSource = coreEngine != null ? coreEngine.Masker.MaskConnectionString(dataSource) : dataSource,
                    Database = database,
                    Provider = provider,
                    IsTransaction = false,
                    DurationMs = durationMs,
                    IsSuccess = exception is null,
                    ErrorMessage = exception?.Message ?? string.Empty
                });
            }

            _engine.Metrics.Counter("db.efcore.queries", "count").Increment();
            _engine.Metrics.Histogram("db.efcore.duration", "ms").Record(Math.Round(durationMs, 2));
        }
        catch
        {
            // Isolate telemetry failure from EF Core execution
        }
    }
}

/// <summary>
/// EF Core <see cref="DbTransactionInterceptor"/> tracking database transaction durations and outcomes.
/// </summary>
public sealed class RuntimeLensDbTransactionInterceptor : DbTransactionInterceptor
{
    private readonly IRuntimeLens _engine;
    private readonly EfCoreInstrumentationOptions _options;

    public RuntimeLensDbTransactionInterceptor(IRuntimeLens engine, EfCoreInstrumentationOptions? options = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options ?? new EfCoreInstrumentationOptions();
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        RecordTransaction(transaction, eventData, "COMMIT", null);
        base.TransactionCommitted(transaction, eventData);
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        RecordTransaction(transaction, eventData, "COMMIT", null);
        return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
    {
        RecordTransaction(transaction, eventData, "ROLLBACK", null);
        base.TransactionRolledBack(transaction, eventData);
    }

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        RecordTransaction(transaction, eventData, "ROLLBACK", null);
        return base.TransactionRolledBackAsync(transaction, eventData, cancellationToken);
    }

    public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData)
    {
        RecordTransaction(transaction, eventData, "FAILED", eventData.Exception);
        base.TransactionFailed(transaction, eventData);
    }

    public override Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        RecordTransaction(transaction, eventData, "FAILED", eventData.Exception);
        return base.TransactionFailedAsync(transaction, eventData, cancellationToken);
    }

    private void RecordTransaction(DbTransaction transaction, TransactionEndEventData eventData, string outcome, Exception? exception)
    {
        if (!_options.TrackTransactions) return;

        try
        {
            var coreEngine = _engine as RuntimeLensEngine;
            if (coreEngine != null && !coreEngine.Options.EnableSqlTracking) return;

            var durationMs = Math.Max(0.0, eventData.Duration.TotalMilliseconds);
            var database = transaction.Connection?.Database ?? string.Empty;
            var provider = eventData.Context?.Database.ProviderName ?? "EntityFrameworkCore";

            using var scope = coreEngine != null
                ? coreEngine.StartInternalScope($"EF Core Transaction ({outcome})", "SQL", eventData.StartTime.UtcDateTime)
                : _engine.StartScope($"EF Core Transaction ({outcome})", "SQL");

            scope.AddTag("db.transaction.outcome", outcome);
            scope.AddTag("db.system", provider);
            if (exception != null) scope.TrackException(exception);

            if (scope is RuntimeLensScope rlScope)
            {
                rlScope.SetExplicitDuration(durationMs);
                rlScope.SetSqlDetails(new SqlDiagnosticInfo
                {
                    CommandText = $"TRANSACTION {outcome}",
                    CommandType = "Transaction",
                    Database = database,
                    Provider = provider,
                    IsTransaction = true,
                    DurationMs = durationMs,
                    IsSuccess = exception is null && outcome != "FAILED",
                    ErrorMessage = exception?.Message ?? string.Empty
                });
            }

            _engine.Metrics.Histogram("db.efcore.transaction.duration", "ms").Record(Math.Round(durationMs, 2));
        }
        catch
        {
        }
    }
}

public static class RuntimeLensEfCoreExtensions
{
    public static IServiceCollection AddRuntimeLensEntityFrameworkCore(
        this IServiceCollection services,
        Action<EfCoreInstrumentationOptions>? configure = null)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));

        var opts = new EfCoreInstrumentationOptions();
        configure?.Invoke(opts);

        services.Configure<EfCoreInstrumentationOptions>(o =>
        {
            o.SlowQueryThresholdMs = opts.SlowQueryThresholdMs;
            o.CaptureCommandText = opts.CaptureCommandText;
            o.TrackTransactions = opts.TrackTransactions;
            o.SuppressDiagnosticSourceDuplicates = opts.SuppressDiagnosticSourceDuplicates;
        });

        services.TryAddSingleton(sp => new RuntimeLensDbCommandInterceptor(
            sp.GetRequiredService<IRuntimeLens>(),
            sp.GetService<IOptions<EfCoreInstrumentationOptions>>()?.Value ?? opts));

        services.TryAddSingleton(sp => new RuntimeLensDbTransactionInterceptor(
            sp.GetRequiredService<IRuntimeLens>(),
            sp.GetService<IOptions<EfCoreInstrumentationOptions>>()?.Value ?? opts));

        return services;
    }

    public static DbContextOptionsBuilder AddRuntimeLensInterceptors(this DbContextOptionsBuilder builder, IServiceProvider serviceProvider)
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (serviceProvider is null) throw new ArgumentNullException(nameof(serviceProvider));

        var cmd = serviceProvider.GetService<RuntimeLensDbCommandInterceptor>();
        var tx = serviceProvider.GetService<RuntimeLensDbTransactionInterceptor>();
        var list = new List<IInterceptor>(2);
        if (cmd != null) list.Add(cmd);
        if (tx != null) list.Add(tx);
        if (list.Count > 0) builder.AddInterceptors(list);
        return builder;
    }

    public static DbContextOptionsBuilder AddRuntimeLensInterceptors(this DbContextOptionsBuilder builder, IRuntimeLens runtimeLens, EfCoreInstrumentationOptions? options = null)
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (runtimeLens is null) throw new ArgumentNullException(nameof(runtimeLens));

        return builder.AddInterceptors(
            new RuntimeLensDbCommandInterceptor(runtimeLens, options),
            new RuntimeLensDbTransactionInterceptor(runtimeLens, options));
    }

    public static DbContextOptionsBuilder<TContext> AddRuntimeLensInterceptors<TContext>(this DbContextOptionsBuilder<TContext> builder, IServiceProvider serviceProvider)
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)builder).AddRuntimeLensInterceptors(serviceProvider);
        return builder;
    }

    public static DbContextOptionsBuilder<TContext> AddRuntimeLensInterceptors<TContext>(this DbContextOptionsBuilder<TContext> builder, IRuntimeLens runtimeLens, EfCoreInstrumentationOptions? options = null)
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)builder).AddRuntimeLensInterceptors(runtimeLens, options);
        return builder;
    }
}
