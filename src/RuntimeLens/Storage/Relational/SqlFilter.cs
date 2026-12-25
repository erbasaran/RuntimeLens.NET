using System.Globalization;
using System.Text;

namespace RuntimeLens.Storage.Relational;

/// <summary>
/// Builds parameterized WHERE clauses. User input is only ever passed as parameter values.
/// </summary>
internal sealed class SqlFilter
{
    private readonly SqlDialect _dialect;
    private readonly StringBuilder _sql = new();

    public SqlFilter(SqlDialect dialect) => _dialect = dialect;

    public List<KeyValuePair<string, object>> Parameters { get; } = new();

    /// <summary>The clause including the WHERE keyword, or an empty string when nothing is filtered.</summary>
    public string Sql => _sql.Length == 0 ? string.Empty : " WHERE " + _sql;

    public SqlFilter Add(string condition)
    {
        if (_sql.Length > 0) _sql.Append(" AND ");
        _sql.Append(condition);
        return this;
    }

    /// <summary>Registers a parameter value and returns its placeholder.</summary>
    public string Bind(object value)
    {
        var name = "p" + Parameters.Count.ToString(CultureInfo.InvariantCulture);
        Parameters.Add(new KeyValuePair<string, object>(name, value));
        return _dialect.Parameter(name);
    }

    public SqlFilter Compare(string column, string op, object value) => Add($"{column} {op} {Bind(value)}");

    public SqlFilter Range(string column, DateTime? fromUtc, DateTime? toUtc)
    {
        if (fromUtc.HasValue) Compare(column, ">=", _dialect.Timestamp(fromUtc.Value));
        if (toUtc.HasValue) Compare(column, "<=", _dialect.Timestamp(toUtc.Value));
        return this;
    }

    public SqlFilter Text(string column, string? value)
        => string.IsNullOrWhiteSpace(value) ? this : Add(_dialect.EqualsText(column, Bind(value!.Trim())));

    public SqlFilter Contains(string column, string? value)
        => string.IsNullOrWhiteSpace(value) ? this : Add(_dialect.Like(column, Bind(_dialect.ContainsPattern(value!.Trim()))));

    /// <summary>Exact identifier lookup that stays index friendly while accepting upper-case input.</summary>
    public string Id(string column, string value)
    {
        var trimmed = value.Trim();
        var lower = trimmed.ToLowerInvariant();
        return trimmed.Equals(lower, StringComparison.Ordinal)
            ? $"{column} = {Bind(trimmed)}"
            : $"({column} = {Bind(trimmed)} OR {column} = {Bind(lower)})";
    }

    public SqlFilter Search(string value, IEnumerable<string> idColumns, IEnumerable<string> textColumns)
    {
        var conditions = idColumns.Select(c => Id(c, value)).ToList();
        var pattern = _dialect.ContainsPattern(value.Trim());
        conditions.AddRange(textColumns.Select(c => _dialect.Like(c, Bind(pattern))));
        return Add("(" + string.Join(" OR ", conditions) + ")");
    }

    public SqlFilter Services(string column, IReadOnlyCollection<string>? allowed)
    {
        if (allowed is null) return this;
        return allowed.Count == 0
            ? Add("1 = 0")
            : Add("(" + string.Join(" OR ", allowed.Select(s => _dialect.EqualsText(column, Bind(s)))) + ")");
    }
}
