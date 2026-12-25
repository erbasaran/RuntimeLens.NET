using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.SqlServer;

internal sealed class SqlServerDialect : SqlDialect
{
    public static readonly SqlServerDialect Instance = new();

    public override int MaxParameters => 1000;

    public override string Parameter(string name) => "@" + name;

    // Text columns are created with a case-insensitive collation, so plain comparisons use the indexes.
    public override string EqualsText(string column, string parameter) => $"{column} = {parameter}";

    public override string Like(string column, string parameter) => $"{column} LIKE {parameter} ESCAPE '\\'";

    public override string ContainsPattern(string value) => base.ContainsPattern(value).Replace("[", "\\[");

    public override string Page(int limit, int offset) => $" OFFSET {Number(offset)} ROWS FETCH NEXT {Number(limit)} ROWS ONLY";

    // OFFSET is only valid after ORDER BY.
    public override string Limit(int rows) => " ORDER BY (SELECT NULL)" + Page(rows, 0);

    public override string ColumnType(SqlColumnType type, int length) => type switch
    {
        // Explicit collations keep the behavior independent of the database default (for example Turkish_CI_AS).
        SqlColumnType.Id => $"nvarchar({Number(length)}) COLLATE Latin1_General_100_BIN2",
        SqlColumnType.Text => $"nvarchar({Number(length)}) COLLATE Latin1_General_100_CI_AS",
        SqlColumnType.Integer => "int",
        SqlColumnType.BigInteger => "bigint",
        SqlColumnType.Double => "float",
        SqlColumnType.Timestamp => "datetime2(7)",
        _ => "varbinary(max)"
    };

    public override string DeleteBatch(string table, string condition, int batchSize) => $"DELETE TOP ({Number(batchSize)}) FROM {table} WITH (READPAST, ROWLOCK) WHERE {condition}";
}
