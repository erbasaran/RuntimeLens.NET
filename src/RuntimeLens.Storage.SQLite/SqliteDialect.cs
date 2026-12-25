using System.Globalization;
using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.SQLite;

internal sealed class SqliteDialect : SqlDialect
{
    public static readonly SqliteDialect Instance = new();

    public override string Parameter(string name) => "$" + name;

    public override string EqualsText(string column, string parameter) => $"{column} = {parameter} COLLATE NOCASE";

    public override string Like(string column, string parameter) => $"{column} LIKE {parameter} ESCAPE '\\'";

    public override string Page(int limit, int offset) => $" LIMIT {Number(limit)} OFFSET {Number(offset)}";

    public override string ColumnType(SqlColumnType type, int length) => type switch
    {
        SqlColumnType.Integer or SqlColumnType.BigInteger => "INTEGER",
        SqlColumnType.Double => "REAL",
        SqlColumnType.Binary => "BLOB",
        _ => "TEXT"
    };

    public override string DeleteBatch(string table, string condition, int batchSize)
        => $"DELETE FROM {table} WHERE rowid IN (SELECT rowid FROM {table} WHERE {condition} LIMIT {Number(batchSize)})";

    /// <summary>Timestamps are stored as sortable round-trip text.</summary>
    public override object Timestamp(DateTime value) => ToUtc(value).ToString("O", CultureInfo.InvariantCulture);
}
