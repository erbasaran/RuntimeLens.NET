using RuntimeLens.Abstractions.Models;
using RuntimeLens.Storage.Relational;
using RuntimeLens.Utils;

namespace RuntimeLens.Analytics;

/// <summary>
/// Brings spans from every source (collectors, integrations, ingestion, and data recorded by earlier versions) into one
/// consistent shape: span kind, category, and a normalized dependency identity.
/// </summary>
internal static class TelemetryNormalizer
{
    private static readonly DateTime OldestPlausibleUtc = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromDays(1);

    /// <summary>
    /// Converts a time to UTC. Missing times and those of a clock that is obviously wrong become the current time: they would create
    /// data files for days that never expire.
    /// </summary>
    public static DateTime NormalizeTimestamp(DateTime value, DateTime nowUtc)
    {
        var utc = SqlDialect.ToUtc(value);
        return utc < OldestPlausibleUtc || utc > nowUtc + MaxClockSkew ? nowUtc : utc;
    }

    public static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    /// <summary>
    /// Normalizes a span and returns whether stores should keep it. Requests for browser noise such as favicons are dropped.
    /// </summary>
    public static bool TryPrepareForStorage(TraceSnapshot? span)
    {
        if (span is null || string.IsNullOrEmpty(span.TraceId)) return false;
        Normalize(span);
        return span.Kind != TelemetrySpanKind.Server || !NoiseFilter.IsNoisePath(span.OperationName);
    }

    public static void Normalize(TraceSnapshot span)
    {
        if (span is null) return;

        span.StartTimestampUtc = NormalizeTimestamp(span.StartTimestampUtc, DateTime.UtcNow);
        if (!IsFinite(span.DurationMs) || span.DurationMs < 0) span.DurationMs = 0;

        if (span.Kind == TelemetrySpanKind.Internal)
        {
            if (span.HttpDetails != null)
            {
                span.Kind = span.HttpDetails.IsOutgoing ? TelemetrySpanKind.Client : TelemetrySpanKind.Server;
            }
            else if (span.SqlDetails is { IsTransaction: false } || span.RedisDetails != null)
            {
                span.Kind = TelemetrySpanKind.Client;
            }
        }

        // RuntimeLens 2.0 clients report outbound HTTP calls with the inbound category.
        if (span.HttpDetails is { IsOutgoing: true } && span.Category.Equals(TelemetryCategories.Http, StringComparison.OrdinalIgnoreCase))
        {
            span.Category = TelemetryCategories.HttpClient;
        }

        span.Dependency ??= ResolveDependency(span);

        // The capturing thread only names the database; the statement is summarized here, away from the request.
        if (span.SqlDetails is { IsTransaction: false } && span.Dependency?.Operation is { Length: > 0 } operation && span.OperationName.StartsWith("SQL ", StringComparison.Ordinal))
        {
            span.OperationName = operation;
            if (span.CallTree != null) span.CallTree.OperationName = operation;
        }
    }

    public static DependencyInfo? ResolveDependency(TraceSnapshot span)
    {
        // A transaction spans several commands (and application code); counting it as a call would distort the database metrics.
        if (span.SqlDetails is { IsTransaction: true }) return null;

        if (span.SqlDetails is { } sql)
        {
            return new DependencyInfo
            {
                Type = DependencyTypes.Database,
                System = ResolveSqlSystem(sql.Provider, sql.DataSource),
                Target = NormalizeDataSource(sql.DataSource),
                Name = sql.Database,
                Operation = SqlSummarizer.Summarize(sql.CommandText)
            };
        }

        if (span.RedisDetails is { } redis)
        {
            return new DependencyInfo
            {
                Type = DependencyTypes.Cache,
                System = "redis",
                Target = NormalizeEndpoint(redis.Endpoint),
                Operation = redis.Command
            };
        }

        if (span.MessagingDetails is { } messaging)
        {
            return new DependencyInfo
            {
                Type = DependencyTypes.Messaging,
                System = messaging.System,
                Target = messaging.Server,
                Name = messaging.Destination,
                Operation = messaging.Operation
            };
        }

        if (span.HttpDetails is { IsOutgoing: true } http)
        {
            var path = Uri.TryCreate(http.Url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : string.Empty;
            return new DependencyInfo
            {
                Type = DependencyTypes.Http,
                System = "http",
                Target = http.Host,
                Operation = path.Length == 0 ? http.Method : $"{http.Method} {PathNormalizer.Normalize(path)}"
            };
        }

        return null;
    }

    /// <summary>
    /// Returns the low-cardinality name used to group a span in aggregated views.
    /// </summary>
    public static string GetGroupName(TraceSnapshot span)
    {
        if (span.IsEntrySpan())
        {
            return span.Endpoint is { Length: > 0 } endpoint ? endpoint : span.OperationName ?? string.Empty;
        }

        return span.Dependency is { Operation.Length: > 0 } dependency ? dependency.Operation : span.OperationName ?? string.Empty;
    }

    public static string ResolveSqlSystem(string? provider, string? dataSource)
    {
        var p = provider ?? string.Empty;
        if (Has(p, "npgsql") || Has(p, "postgre")) return "postgresql";
        if (Has(p, "mysql") || Has(p, "maria")) return "mysql";
        if (Has(p, "oracle")) return "oracle";
        if (Has(p, "sqlite")) return "sqlite";
        if (Has(p, "firebird")) return "firebird";
        if (Has(p, "db2")) return "db2";
        if (Has(p, "clickhouse")) return "clickhouse";
        if (Has(p, "snowflake")) return "snowflake";
        if (Has(p, "sqlclient") || Has(p, "sqlserver") || Has(p, "mssql") || Has(p, "sql_server")) return "mssql";
        return !string.IsNullOrEmpty(dataSource) && dataSource!.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ? "sqlite" : "sql";
    }

    public static string NormalizeDataSource(string? dataSource)
    {
        if (string.IsNullOrWhiteSpace(dataSource)) return string.Empty;
        var value = dataSource!.Trim();

        if (value.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) value = value.Substring(4);
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && value.Contains("://"))
        {
            return uri.IsDefaultPort || uri.Port <= 0 ? uri.Host : uri.Host + ":" + uri.Port;
        }

        // Embedded databases report a file path: keep the file name only.
        if (value.IndexOf('/') >= 0 || (value.IndexOf('\\') >= 0 && value.IndexOf(':') == 1))
        {
            var separator = value.LastIndexOfAny(new[] { '/', '\\' });
            if (separator >= 0 && separator < value.Length - 1 && value.IndexOf('.', separator) > 0 && value.IndexOf(':', separator) < 0)
            {
                return value.Substring(separator + 1);
            }
        }

        return value.Replace(',', ':').Replace(" ", string.Empty);
    }

    private static string NormalizeEndpoint(string? endpoint)
    {
        if (string.IsNullOrEmpty(endpoint)) return string.Empty;
        const string unspecified = "Unspecified/";
        return endpoint!.StartsWith(unspecified, StringComparison.OrdinalIgnoreCase) ? endpoint.Substring(unspecified.Length) : endpoint;
    }

    private static bool Has(string source, string value) => source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
}
