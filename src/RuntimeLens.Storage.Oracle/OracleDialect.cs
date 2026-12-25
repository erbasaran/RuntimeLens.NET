using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.Oracle;

internal sealed class OracleDialect : SqlDialect
{
    public static readonly OracleDialect Instance = new();

    /// <summary>VARCHAR2 is limited to 4000 bytes, which is 1000 characters of the widest encoding.</summary>
    public override int MaxTextLength => 1000;

    /// <summary>Oracle limits an IN list to 1000 expressions.</summary>
    public override int MaxParameters => 1000;

    public override string Parameter(string name) => ":" + name;

    // Matches the function-based indexes on LOWER(column).
    public override string EqualsText(string column, string parameter) => $"LOWER({column}) = LOWER({parameter})";

    public override string Like(string column, string parameter) => $"LOWER({column}) LIKE LOWER({parameter}) ESCAPE '\\'";

    public override string Page(int limit, int offset) => $" OFFSET {Number(offset)} ROWS FETCH NEXT {Number(limit)} ROWS ONLY";

    public override string Modulo(string left, string right) => $"MOD({left}, {right})";

    public override string ColumnType(SqlColumnType type, int length) => type switch
    {
        SqlColumnType.Id => $"VARCHAR2({Number(length)} CHAR)",
        SqlColumnType.Text => $"VARCHAR2({Number(Math.Min(length, MaxTextLength))} CHAR)",
        SqlColumnType.Integer => "NUMBER(10)",
        SqlColumnType.BigInteger => "NUMBER(19)",
        SqlColumnType.Double => "BINARY_DOUBLE",
        SqlColumnType.Timestamp => "TIMESTAMP(6)",
        _ => "BLOB"
    };

    public override string DeleteBatch(string table, string condition, int batchSize) => $"DELETE FROM {table} WHERE {condition} AND ROWNUM <= {Number(batchSize)}";

    /// <summary>Columns have no time zone; values are always UTC.</summary>
    public override object Timestamp(DateTime value) => DateTime.SpecifyKind(ToUtc(value), DateTimeKind.Unspecified);
}
