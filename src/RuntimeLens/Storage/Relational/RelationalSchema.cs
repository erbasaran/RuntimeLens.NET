#if NET8_0_OR_GREATER
namespace RuntimeLens.Storage.Relational;

internal sealed record SqlColumn(string Name, SqlColumnType Type, int Length = 0, bool Nullable = false);

/// <summary>An index over plain columns. <paramref name="TextColumn"/> is compared without regard to case.</summary>
internal sealed record SqlIndex(string Name, string? TextColumn, params string[] Columns);

internal sealed class SqlTable
{
    public SqlTable(string name, string key, string? timeColumn, SqlColumn[] columns, params SqlIndex[] indexes)
    {
        Name = name;
        Key = key;
        TimeColumn = timeColumn;
        Columns = columns;
        Indexes = indexes;
        KeyIndex = Array.FindIndex(columns, c => c.Name == key);
    }

    public string Name { get; }

    /// <summary>Primary key column.</summary>
    public string Key { get; }
    public int KeyIndex { get; }

    /// <summary>Column that orders rows by age, used for physical clustering and retention.</summary>
    public string? TimeColumn { get; }
    public SqlColumn[] Columns { get; }
    public SqlIndex[] Indexes { get; }
}

/// <summary>
/// Tables shared by all database servers. Searchable values have columns; the complete record is kept in the payload.
/// </summary>
internal static class RelationalSchema
{
    public static readonly SqlTable Traces = new("traces", "span_id", "start_timestamp_utc",
    [
        new("span_id", SqlColumnType.Id, 64),
        new("trace_id", SqlColumnType.Id, 64),
        new("parent_span_id", SqlColumnType.Id, 64, Nullable: true),
        new("service_name", SqlColumnType.Text, 200, Nullable: true),
        new("environment", SqlColumnType.Text, 100, Nullable: true),
        new("instance_id", SqlColumnType.Text, 200, Nullable: true),
        new("operation_name", SqlColumnType.Text, 1000, Nullable: true),
        new("category", SqlColumnType.Text, 200, Nullable: true),
        new("endpoint", SqlColumnType.Text, 1000, Nullable: true),
        new("http_status_code", SqlColumnType.Integer, Nullable: true),
        new("start_timestamp_utc", SqlColumnType.Timestamp),
        new("duration_ms", SqlColumnType.Double),
        new("memory_allocated_bytes", SqlColumnType.BigInteger),
        new("has_error", SqlColumnType.Integer),
        new("exception_message", SqlColumnType.Text, 2000, Nullable: true),
        new("search_text", SqlColumnType.Text, 2000, Nullable: true),
        new("kind", SqlColumnType.Integer),
        new("is_entry", SqlColumnType.Integer),
        new("dependency_system", SqlColumnType.Text, 60, Nullable: true),
        new("dependency_target", SqlColumnType.Text, 300, Nullable: true),
        new("payload_json", SqlColumnType.Binary)
    ],
        new SqlIndex("traces_ts", null, "start_timestamp_utc"),
        new SqlIndex("traces_trace", null, "trace_id"),
        new SqlIndex("traces_entry", null, "is_entry", "start_timestamp_utc"),
        new SqlIndex("traces_error", null, "has_error", "start_timestamp_utc"),
        new SqlIndex("traces_category", "category", "start_timestamp_utc"),
        new SqlIndex("traces_service", "service_name", "start_timestamp_utc"));

    public static readonly SqlTable Logs = new("logs", "id", "timestamp_utc",
    [
        new("id", SqlColumnType.Id, 64),
        new("timestamp_utc", SqlColumnType.Timestamp),
        new("severity", SqlColumnType.Integer),
        new("category", SqlColumnType.Text, 300, Nullable: true),
        new("service_name", SqlColumnType.Text, 200, Nullable: true),
        new("environment", SqlColumnType.Text, 100, Nullable: true),
        new("instance_id", SqlColumnType.Text, 200, Nullable: true),
        new("trace_id", SqlColumnType.Id, 64, Nullable: true),
        new("correlation_id", SqlColumnType.Id, 128, Nullable: true),
        new("endpoint", SqlColumnType.Text, 1000, Nullable: true),
        new("message", SqlColumnType.Text, 2000, Nullable: true),
        new("has_error", SqlColumnType.Integer),
        new("exception_type", SqlColumnType.Text, 300, Nullable: true),
        new("exception_message", SqlColumnType.Text, 2000, Nullable: true),
        new("search_text", SqlColumnType.Text, 2000, Nullable: true),
        new("payload_json", SqlColumnType.Binary)
    ],
        new SqlIndex("logs_ts", null, "timestamp_utc"),
        new SqlIndex("logs_severity", null, "severity", "timestamp_utc"),
        new SqlIndex("logs_trace", null, "trace_id"),
        new SqlIndex("logs_service", "service_name", "timestamp_utc"));

    public static readonly SqlTable Metrics = new("metrics", "id", "timestamp_utc",
    [
        new("id", SqlColumnType.Id, 64),
        new("timestamp_utc", SqlColumnType.Timestamp),
        new("name", SqlColumnType.Text, 200),
        new("service_name", SqlColumnType.Text, 200, Nullable: true),
        new("environment", SqlColumnType.Text, 100, Nullable: true),
        new("instance_id", SqlColumnType.Text, 200, Nullable: true),
        new("payload_json", SqlColumnType.Binary)
    ],
        new SqlIndex("metrics_ts", null, "timestamp_utc"),
        new SqlIndex("metrics_name", "name", "timestamp_utc"));

    public static readonly SqlTable RuntimeSnapshots = new("runtime_snapshots", "id", "timestamp_utc",
    [
        new("id", SqlColumnType.Id, 64),
        new("timestamp_utc", SqlColumnType.Timestamp),
        new("service_name", SqlColumnType.Text, 200, Nullable: true),
        new("environment", SqlColumnType.Text, 100, Nullable: true),
        new("instance_id", SqlColumnType.Text, 200, Nullable: true),
        new("payload_json", SqlColumnType.Binary)
    ],
        new SqlIndex("runtime_ts", null, "timestamp_utc"));

    public static readonly SqlTable Alerts = new("alerts", "id", "timestamp_utc",
    [
        new("id", SqlColumnType.Id, 64),
        new("timestamp_utc", SqlColumnType.Timestamp),
        new("rule_id", SqlColumnType.Text, 200, Nullable: true),
        new("severity", SqlColumnType.Integer),
        new("state", SqlColumnType.Integer),
        new("service_name", SqlColumnType.Text, 200, Nullable: true),
        new("environment", SqlColumnType.Text, 100, Nullable: true),
        new("instance_id", SqlColumnType.Text, 200, Nullable: true),
        new("payload_json", SqlColumnType.Binary)
    ],
        new SqlIndex("alerts_ts", null, "timestamp_utc"),
        new SqlIndex("alerts_state", null, "state", "timestamp_utc"));

    public static readonly SqlTable Rollups = new("span_rollups", "id", "bucket_utc",
    [
        new("id", SqlColumnType.Id, 64),
        new("resolution_seconds", SqlColumnType.Integer),
        new("bucket_utc", SqlColumnType.Timestamp),
        new("service_name", SqlColumnType.Text, 200, Nullable: true),
        new("environment", SqlColumnType.Text, 100, Nullable: true),
        new("instance_id", SqlColumnType.Text, 200, Nullable: true),
        new("is_entry", SqlColumnType.Integer),
        new("kind", SqlColumnType.Integer),
        new("category", SqlColumnType.Text, 200, Nullable: true),
        new("name", SqlColumnType.Text, 200, Nullable: true),
        new("dependency_type", SqlColumnType.Text, 40, Nullable: true),
        new("dependency_system", SqlColumnType.Text, 60, Nullable: true),
        new("dependency_target", SqlColumnType.Text, 300, Nullable: true),
        new("dependency_name", SqlColumnType.Text, 300, Nullable: true),
        new("status_code", SqlColumnType.Integer),
        new("error_type", SqlColumnType.Text, 300, Nullable: true),
        new("call_count", SqlColumnType.BigInteger),
        new("error_count", SqlColumnType.BigInteger),
        new("sum_duration_ms", SqlColumnType.Double),
        new("max_duration_ms", SqlColumnType.Double),
        new("sum_memory_bytes", SqlColumnType.BigInteger),
        new("histogram", SqlColumnType.Binary)
    ],
        new SqlIndex("rollups_bucket", null, "resolution_seconds", "bucket_utc"));

    public static readonly SqlTable Audit = new("audit_logs", "id", "timestamp_utc",
    [
        new("id", SqlColumnType.Id, 64),
        new("timestamp_utc", SqlColumnType.Timestamp),
        new("username", SqlColumnType.Text, 200, Nullable: true),
        new("role", SqlColumnType.Text, 60, Nullable: true),
        new("action", SqlColumnType.Text, 200, Nullable: true),
        new("target", SqlColumnType.Text, 500, Nullable: true),
        new("details", SqlColumnType.Text, 2000, Nullable: true),
        new("ip_address", SqlColumnType.Text, 100, Nullable: true),
        new("success", SqlColumnType.Integer)
    ],
        new SqlIndex("audit_ts", null, "timestamp_utc"));

    /// <summary>Dashboards, users, and settings: few rows that are always read as a whole.</summary>
    public static readonly SqlTable Documents = new("documents", "id", null,
    [
        new("id", SqlColumnType.Id, 128),
        new("kind", SqlColumnType.Id, 40),
        new("updated_at_utc", SqlColumnType.Timestamp),
        new("payload_json", SqlColumnType.Binary)
    ],
        new SqlIndex("documents_kind", null, "kind"));

    /// <summary>Jobs that only one of the connected processes may do at a time.</summary>
    public static readonly SqlTable Leases = new("leases", "name", null,
    [
        new("name", SqlColumnType.Id, 400),
        new("owner", SqlColumnType.Id, 64),
        new("expires_utc", SqlColumnType.Timestamp)
    ]);

    public static readonly SqlTable[] All = [Traces, Logs, Metrics, RuntimeSnapshots, Alerts, Rollups, Audit, Documents, Leases];
}
#endif
