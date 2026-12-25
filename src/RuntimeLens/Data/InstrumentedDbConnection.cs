using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using RuntimeLens.Abstractions;
using RuntimeLens.Collectors;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens.Data;

/// <summary>
/// Records the commands of ADO.NET providers that publish no diagnostics of their own, such as SQLite, Firebird, or DB2.
/// SQL Server, PostgreSQL, MySQL (MySqlConnector), Oracle, and EF Core are recorded automatically and need no wrapper.
/// </summary>
public static class RuntimeLensDbConnectionExtensions
{
    /// <summary>
    /// Wraps a connection so that every command executed through it, for example with Dapper, is recorded.
    /// </summary>
    public static DbConnection WithRuntimeLens(this DbConnection connection, IRuntimeLens runtimeLens)
    {
        if (connection is null) throw new ArgumentNullException(nameof(connection));
        if (runtimeLens is null) throw new ArgumentNullException(nameof(runtimeLens));
        return connection is InstrumentedDbConnection || runtimeLens is not RuntimeLensEngine engine
            ? connection
            : new InstrumentedDbConnection(connection, engine);
    }
}

/// <summary>
/// <see cref="DbConnection"/> decorator whose commands report their duration and outcome to RuntimeLens.
/// </summary>
public sealed class InstrumentedDbConnection : DbConnection
{
    private readonly RuntimeLensEngine _engine;

    internal InstrumentedDbConnection(DbConnection inner, RuntimeLensEngine engine)
    {
        InnerConnection = inner;
        _engine = engine;
        inner.StateChange += OnInnerStateChange;
    }

    /// <summary>The connection of the underlying provider.</summary>
    public DbConnection InnerConnection { get; }

    [AllowNull]
    public override string ConnectionString
    {
        get => InnerConnection.ConnectionString;
        set => InnerConnection.ConnectionString = value;
    }

    public override int ConnectionTimeout => InnerConnection.ConnectionTimeout;
    public override string Database => InnerConnection.Database;
    public override string DataSource => InnerConnection.DataSource;
    public override string ServerVersion => InnerConnection.ServerVersion;
    public override ConnectionState State => InnerConnection.State;

    public override void ChangeDatabase(string databaseName) => InnerConnection.ChangeDatabase(databaseName);
    public override void Open() => InnerConnection.Open();
    public override Task OpenAsync(CancellationToken cancellationToken) => InnerConnection.OpenAsync(cancellationToken);
    public override void Close() => InnerConnection.Close();
    public override DataTable GetSchema() => InnerConnection.GetSchema();
    public override DataTable GetSchema(string collectionName) => InnerConnection.GetSchema(collectionName);
    public override DataTable GetSchema(string collectionName, string?[] restrictionValues) => InnerConnection.GetSchema(collectionName, restrictionValues);
    public override void EnlistTransaction(System.Transactions.Transaction? transaction) => InnerConnection.EnlistTransaction(transaction);

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        => new InstrumentedDbTransaction(this, InnerConnection.BeginTransaction(isolationLevel));

    protected override DbCommand CreateDbCommand() => new InstrumentedDbCommand(this, InnerConnection.CreateCommand(), _engine);

#if NET8_0_OR_GREATER
    public override Task CloseAsync() => InnerConnection.CloseAsync();
    public override Task ChangeDatabaseAsync(string databaseName, CancellationToken cancellationToken = default) => InnerConnection.ChangeDatabaseAsync(databaseName, cancellationToken);

    protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
        => new InstrumentedDbTransaction(this, await InnerConnection.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false));

    public override async ValueTask DisposeAsync()
    {
        InnerConnection.StateChange -= OnInnerStateChange;
        await InnerConnection.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
#endif

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            InnerConnection.StateChange -= OnInnerStateChange;
            InnerConnection.Dispose();
        }
        base.Dispose(disposing);
    }

    private void OnInnerStateChange(object sender, StateChangeEventArgs args) => OnStateChange(args);
}

internal sealed class InstrumentedDbTransaction : DbTransaction
{
    private readonly InstrumentedDbConnection _connection;

    public InstrumentedDbTransaction(InstrumentedDbConnection connection, DbTransaction inner)
    {
        _connection = connection;
        Inner = inner;
    }

    public DbTransaction Inner { get; }
    public override IsolationLevel IsolationLevel => Inner.IsolationLevel;
    protected override DbConnection? DbConnection => Inner.Connection is null ? null : _connection;
    public override void Commit() => Inner.Commit();
    public override void Rollback() => Inner.Rollback();

#if NET8_0_OR_GREATER
    public override bool SupportsSavepoints => Inner.SupportsSavepoints;
    public override Task CommitAsync(CancellationToken cancellationToken = default) => Inner.CommitAsync(cancellationToken);
    public override Task RollbackAsync(CancellationToken cancellationToken = default) => Inner.RollbackAsync(cancellationToken);
    public override void Save(string savepointName) => Inner.Save(savepointName);
    public override void Rollback(string savepointName) => Inner.Rollback(savepointName);
    public override void Release(string savepointName) => Inner.Release(savepointName);
    public override Task SaveAsync(string savepointName, CancellationToken cancellationToken = default) => Inner.SaveAsync(savepointName, cancellationToken);
    public override Task RollbackAsync(string savepointName, CancellationToken cancellationToken = default) => Inner.RollbackAsync(savepointName, cancellationToken);
    public override Task ReleaseAsync(string savepointName, CancellationToken cancellationToken = default) => Inner.ReleaseAsync(savepointName, cancellationToken);

    public override async ValueTask DisposeAsync()
    {
        await Inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
#endif

    protected override void Dispose(bool disposing)
    {
        if (disposing) Inner.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class InstrumentedDbCommand : DbCommand
{
    private readonly DbCommand _inner;
    private readonly RuntimeLensEngine _engine;
    private InstrumentedDbConnection? _connection;
    private InstrumentedDbTransaction? _transaction;

    public InstrumentedDbCommand(InstrumentedDbConnection connection, DbCommand inner, RuntimeLensEngine engine)
    {
        _connection = connection;
        _inner = inner;
        _engine = engine;
    }

    [AllowNull]
    public override string CommandText
    {
        get => _inner.CommandText;
        set => _inner.CommandText = value;
    }

    public override int CommandTimeout
    {
        get => _inner.CommandTimeout;
        set => _inner.CommandTimeout = value;
    }

    public override CommandType CommandType
    {
        get => _inner.CommandType;
        set => _inner.CommandType = value;
    }

    public override bool DesignTimeVisible
    {
        get => _inner.DesignTimeVisible;
        set => _inner.DesignTimeVisible = value;
    }

    public override UpdateRowSource UpdatedRowSource
    {
        get => _inner.UpdatedRowSource;
        set => _inner.UpdatedRowSource = value;
    }

    protected override DbConnection? DbConnection
    {
        get => _connection;
        set
        {
            _connection = value as InstrumentedDbConnection;
            _inner.Connection = _connection != null ? _connection.InnerConnection : value;
        }
    }

    protected override DbTransaction? DbTransaction
    {
        get => _transaction;
        set
        {
            _transaction = value as InstrumentedDbTransaction;
            _inner.Transaction = _transaction != null ? _transaction.Inner : value;
        }
    }

    protected override DbParameterCollection DbParameterCollection => _inner.Parameters;

    public override void Cancel() => _inner.Cancel();
    public override void Prepare() => _inner.Prepare();
    protected override DbParameter CreateDbParameter() => _inner.CreateParameter();

    public override int ExecuteNonQuery() => Execute(static (command, _) => command.ExecuteNonQuery(), CommandBehavior.Default);
    public override object? ExecuteScalar() => Execute(static (command, _) => command.ExecuteScalar(), CommandBehavior.Default);
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => Execute(static (command, b) => command.ExecuteReader(b), behavior);

    public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        => ExecuteAsync(static (command, _, token) => command.ExecuteNonQueryAsync(token), CommandBehavior.Default, cancellationToken);

    public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        => ExecuteAsync(static (command, _, token) => command.ExecuteScalarAsync(token), CommandBehavior.Default, cancellationToken)!;

    protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        => ExecuteAsync(static (command, b, token) => command.ExecuteReaderAsync(b, token), behavior, cancellationToken);

    private T Execute<T>(Func<DbCommand, CommandBehavior, T> operation, CommandBehavior behavior)
    {
        if (!ShouldRecord()) return operation(_inner, behavior);

        var startUtc = DateTime.UtcNow;
        var timestamp = RuntimeHelper.GetTimestamp();
        // The provider might publish diagnostics after all; the wrapper is the single source for this command.
        using var suppression = RuntimeLensActivityContext.SuppressSqlDiagnosticListener();
        try
        {
            var result = operation(_inner, behavior);
            Record(startUtc, timestamp, null);
            return result;
        }
        catch (Exception ex)
        {
            Record(startUtc, timestamp, ex);
            throw;
        }
    }

    private async Task<T> ExecuteAsync<T>(Func<DbCommand, CommandBehavior, CancellationToken, Task<T>> operation, CommandBehavior behavior, CancellationToken cancellationToken)
    {
        if (!ShouldRecord()) return await operation(_inner, behavior, cancellationToken).ConfigureAwait(false);

        var startUtc = DateTime.UtcNow;
        var timestamp = RuntimeHelper.GetTimestamp();
        using var suppression = RuntimeLensActivityContext.SuppressSqlDiagnosticListener();
        try
        {
            var result = await operation(_inner, behavior, cancellationToken).ConfigureAwait(false);
            Record(startUtc, timestamp, null);
            return result;
        }
        catch (Exception ex)
        {
            Record(startUtc, timestamp, ex);
            throw;
        }
    }

    private bool ShouldRecord()
        => _engine.Options.EnableSqlTracking && !RuntimeLensActivityContext.IsSqlSuppressed && _engine.CanCaptureDependency();

    private void Record(DateTime startUtc, long timestamp, Exception? exception)
    {
        try
        {
            DiagnosticSourceListener.CaptureCommand(_engine, _inner, startUtc, RuntimeHelper.GetElapsedMilliseconds(timestamp), exception);
        }
        catch
        {
            // Never affect the application
        }
    }

#if NET8_0_OR_GREATER
    public override Task PrepareAsync(CancellationToken cancellationToken = default) => _inner.PrepareAsync(cancellationToken);

    public override async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
#endif

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}
