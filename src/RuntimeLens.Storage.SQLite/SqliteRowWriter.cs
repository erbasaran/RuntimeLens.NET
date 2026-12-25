using System.Buffers;
using System.Text;
using Microsoft.Data.Sqlite;
using RuntimeLens.Storage.Relational;
using SQLitePCL;

namespace RuntimeLens.Storage.SQLite;

/// <summary>
/// Reuses one prepared INSERT statement for all rows of a batch. Values are bound directly in the order of the columns:
/// <see cref="SqliteCommand"/> looks up every parameter by name and allocates for each value, which adds up with millions of rows.
/// </summary>
internal sealed class SqliteRowWriter : IDisposable
{
    private const int MaxLockWaitMs = 30_000;
    private const int LockRetryMs = 10;

    private static readonly byte[] Terminator = [0];

    private readonly sqlite3 _database;
    private readonly sqlite3_stmt _statement;
    private readonly int _columnCount;
    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(4096);
    private int _bound;

    /// <param name="connection">An open connection. The rows belong to its current transaction.</param>
    /// <param name="table">Name of the table.</param>
    /// <param name="replace">Overwrites rows that exist already. Otherwise they stay as they are.</param>
    /// <param name="columns">Names of the columns. The last one may be <c>null</c> when the table does not have it.</param>
    public SqliteRowWriter(SqliteConnection connection, string table, bool replace, params string?[] columns)
    {
        var names = columns.Where(c => c is not null).ToList();
        _columnCount = names.Count;
        _database = connection.Handle ?? throw new InvalidOperationException("The connection is not open.");
        var sql = $"INSERT{(replace ? " OR REPLACE" : string.Empty)} INTO {table} ({string.Join(", ", names)}) VALUES ({string.Join(", ", names.Select(_ => "?"))}){(replace ? string.Empty : " ON CONFLICT DO NOTHING")};";
        Check(raw.sqlite3_prepare_v2(_database, sql, out _statement));
    }

    /// <summary>Missing text is stored as an empty string because text columns are not nullable.</summary>
    public SqliteRowWriter Text(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            // An empty span would be bound as NULL.
            if (NextColumn()) Check(raw.sqlite3_bind_text(_statement, _bound, utf8z.FromSpan(Terminator)));
            return this;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(value!.Length);
        if (maxBytes > _buffer.Length)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = ArrayPool<byte>.Shared.Rent(maxBytes);
        }
        var length = Encoding.UTF8.GetBytes(value, 0, value.Length, _buffer, 0);
        if (NextColumn()) Check(raw.sqlite3_bind_text(_statement, _bound, new ReadOnlySpan<byte>(_buffer, 0, length)));
        return this;
    }

    public SqliteRowWriter Time(DateTime value) => Text((string)SqliteDialect.Instance.Timestamp(value));

    public SqliteRowWriter Integer(long? value)
    {
        if (NextColumn()) Check(value is { } number ? raw.sqlite3_bind_int64(_statement, _bound, number) : raw.sqlite3_bind_null(_statement, _bound));
        return this;
    }

    public SqliteRowWriter Real(double value)
    {
        // SQLite has no NaN: it would store NULL.
        if (NextColumn()) Check(raw.sqlite3_bind_double(_statement, _bound, double.IsNaN(value) ? 0 : value));
        return this;
    }

    public SqliteRowWriter Blob(byte[] value)
    {
        if (NextColumn()) Check(raw.sqlite3_bind_blob(_statement, _bound, value));
        return this;
    }

    /// <summary>Inserts the row whose values have been bound and starts the next one.</summary>
    /// <returns><c>false</c> when a row with this key exists already and was left as it is.</returns>
    public bool WriteRow()
    {
        if (_bound < _columnCount) throw new InvalidOperationException($"{_bound} of {_columnCount} columns have a value.");
        _bound = 0;

        // Databases in memory lock single tables, for which the busy timeout of SQLite does not apply.
        var result = raw.sqlite3_step(_statement);
        for (var waited = 0; (result & 0xFF) is raw.SQLITE_BUSY or raw.SQLITE_LOCKED && waited < MaxLockWaitMs; waited += LockRetryMs)
        {
            raw.sqlite3_reset(_statement);
            Thread.Sleep(LockRetryMs);
            result = raw.sqlite3_step(_statement);
        }

        try
        {
            if (result != raw.SQLITE_DONE) Check(result);
            return raw.sqlite3_changes(_database) > 0;
        }
        finally
        {
            raw.sqlite3_reset(_statement);
        }
    }

    public void Dispose()
    {
        _statement.Dispose();
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
    }

    /// <summary>The value of an optional last column is ignored when the table does not have it.</summary>
    private bool NextColumn() => ++_bound <= _columnCount;

    private void Check(int result)
    {
        if (result != raw.SQLITE_OK) SqliteException.ThrowExceptionForRC(result, _database);
    }
}
