using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.PostgreSql;

internal sealed class PostgreSqlDialect : SqlDialect
{
    public static readonly PostgreSqlDialect Instance = new();

    public override int MaxParameters => 10_000;

    public override string Parameter(string name) => "@" + name;

    // Matches the expression indexes on lower(column).
    public override string EqualsText(string column, string parameter) => $"lower({column}) = lower({parameter})";

    public override string Like(string column, string parameter) => $"{column} ILIKE {parameter}";

    public override string Page(int limit, int offset) => offset == 0 ? $" LIMIT {Number(limit)}" : $" LIMIT {Number(limit)} OFFSET {Number(offset)}";

    public override string ColumnType(SqlColumnType type, int length) => type switch
    {
        SqlColumnType.Integer => "integer",
        SqlColumnType.BigInteger => "bigint",
        SqlColumnType.Double => "double precision",
        SqlColumnType.Timestamp => "timestamptz",
        SqlColumnType.Binary => "bytea",
        _ => "text"
    };

    public override string DeleteBatch(string table, string condition, int batchSize)
        => $"DELETE FROM {table} WHERE ctid = ANY(ARRAY(SELECT ctid FROM {table} WHERE {condition} LIMIT {Number(batchSize)} FOR UPDATE SKIP LOCKED))";
}
