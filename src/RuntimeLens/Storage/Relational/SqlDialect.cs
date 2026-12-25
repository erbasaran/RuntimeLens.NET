using System.Globalization;

namespace RuntimeLens.Storage.Relational;

/// <summary>Portable column types used by the relational schema.</summary>
internal enum SqlColumnType
{
    /// <summary>Case-sensitive ASCII identifier such as a trace or span id.</summary>
    Id,
    Text,
    Integer,
    BigInteger,
    Double,
    Timestamp,
    Binary
}

/// <summary>
/// Differences between SQL products that matter to RuntimeLens queries. Everything else is written once and shared.
/// </summary>
internal abstract class SqlDialect
{
    /// <summary>Longest text that can be stored in a searchable column. Complete values are always kept in the payload.</summary>
    public virtual int MaxTextLength => 2000;

    /// <summary>Largest number of parameters the product accepts in one command.</summary>
    public virtual int MaxParameters => 900;

    public abstract string Parameter(string name);

    /// <summary>Case-insensitive equality between a column and a parameter.</summary>
    public abstract string EqualsText(string column, string parameter);

    /// <summary>Case-insensitive LIKE. The parameter value is produced by <see cref="ContainsPattern"/>.</summary>
    public abstract string Like(string column, string parameter);

    public virtual string ContainsPattern(string value)
        => "%" + value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    public abstract string Page(int limit, int offset);

    public abstract string ColumnType(SqlColumnType type, int length);

    /// <summary>Deletes at most <paramref name="batchSize"/> matching rows so that retention never holds long locks.</summary>
    public abstract string DeleteBatch(string table, string condition, int batchSize);

    /// <summary>Limits a subquery without defining an order.</summary>
    public virtual string Limit(int rows) => Page(rows, 0);

    public virtual string Modulo(string left, string right) => $"{left} % {right}";

    /// <summary>Converts a UTC timestamp to the value bound to parameters and stored in timestamp columns.</summary>
    public virtual object Timestamp(DateTime value) => ToUtc(value);

    public static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    protected static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
