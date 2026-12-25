using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using RuntimeLens.Collectors;
using RuntimeLens.Utils;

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

    public RuntimeLensDbCommandInterceptor(IRuntimeLens engine, EfCoreInstrumentationOptions? options = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options ?? new EfCoreInstrumentationOptions();
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Begin(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Begin(command);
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
        Begin(command);
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Begin(command);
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
        Begin(command);
        return base.ScalarExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Begin(command);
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

    public override void CommandCanceled(DbCommand command, CommandEndEventData eventData)
    {
        RecordCommand(command, eventData, new OperationCanceledException("Database command was canceled."));
        base.CommandCanceled(command, eventData);
    }

    public override Task CommandCanceledAsync(DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default)
    {
        RecordCommand(command, eventData, new OperationCanceledException("Database command was canceled."));
        return base.CommandCanceledAsync(command, eventData, cancellationToken);
    }

    private void Begin(DbCommand command)
    {
        // The built-in EF Core listener would report the same command a second time.
        if (_options.SuppressDiagnosticSourceDuplicates) DiagnosticSourceListener.MarkIntercepted(command);
    }

    private void RecordCommand(DbCommand command, CommandEndEventData eventData, Exception? exception)
    {
        try
        {
            var provider = eventData.Context?.Database.ProviderName ?? command.GetType().Namespace ?? "EntityFrameworkCore";
            var durationMs = Math.Max(0.0, eventData.Duration.TotalMilliseconds);
            var commandText = command.CommandText ?? string.Empty;

            EfCoreTelemetry.Record(_engine, new SqlDiagnosticInfo
            {
                CommandText = _options.CaptureCommandText ? commandText : "[SQL capture disabled]",
                CommandType = command.CommandType.ToString(),
                DataSource = command.Connection?.DataSource ?? string.Empty,
                Database = command.Connection?.Database ?? string.Empty,
                Provider = provider,
                DurationMs = durationMs,
                IsSuccess = exception is null,
                ErrorMessage = exception?.Message ?? string.Empty
            }, eventData.StartTime.UtcDateTime, exception, span =>
            {
                if (durationMs >= _options.SlowQueryThresholdMs) span.Tags.Add(new DiagnosticTag("db.slow", "true"));
                if (!_options.CaptureCommandText)
                {
                    // The statement is hidden, but its verb and table still identify the query in aggregated views.
                    span.Dependency = TelemetryNormalizer.ResolveDependency(span);
                    if (span.Dependency != null) span.Dependency.Operation = SqlSummarizer.Summarize(commandText);
                }
            });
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
            EfCoreTelemetry.Record(_engine, new SqlDiagnosticInfo
            {
                CommandText = $"TRANSACTION {outcome}",
                CommandType = "Transaction",
                Database = transaction.Connection?.Database ?? string.Empty,
                Provider = eventData.Context?.Database.ProviderName ?? "EntityFrameworkCore",
                IsTransaction = true,
                DurationMs = Math.Max(0.0, eventData.Duration.TotalMilliseconds),
                IsSuccess = exception is null,
                ErrorMessage = exception?.Message ?? string.Empty
            }, eventData.StartTime.UtcDateTime, exception, span =>
            {
                span.Kind = TelemetrySpanKind.Internal;
                span.OperationName = $"SQL TRANSACTION {outcome}";
                span.Tags.Add(new DiagnosticTag("db.transaction.outcome", outcome));
            });
        }
        catch
        {
            // Isolate telemetry failure from EF Core execution
        }
    }
}

internal static class EfCoreTelemetry
{
    public static void Record(IRuntimeLens engine, SqlDiagnosticInfo details, DateTime startUtc, Exception? exception, Action<TraceSnapshot> enrich)
    {
        if (engine is not RuntimeLensEngine core || !core.Options.EnableSqlTracking || !core.CanCaptureDependency()) return;

        DiagnosticSourceListener.CaptureSql(
            core,
            details,
            startUtc,
            exception != null ? DiagnosticExceptionInfo.FromException(exception) : null,
            enrich: enrich);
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
