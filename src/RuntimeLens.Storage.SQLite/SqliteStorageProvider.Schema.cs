namespace RuntimeLens.Storage.SQLite;

public sealed partial class SqliteStorageProvider
{
    private const string MetaSchemaSql = @"
CREATE TABLE IF NOT EXISTS alert_history (
    id TEXT PRIMARY KEY,
    rule_id TEXT NOT NULL,
    rule_name TEXT NOT NULL,
    severity INTEGER NOT NULL,
    state INTEGER NOT NULL,
    trace_id TEXT NOT NULL,
    service_name TEXT NOT NULL,
    timestamp_utc TEXT NOT NULL,
    payload_json BLOB NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_alerts_ts ON alert_history (timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_alerts_state ON alert_history (state, timestamp_utc DESC);

CREATE TABLE IF NOT EXISTS dashboards (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    description TEXT NOT NULL,
    schema_version INTEGER NOT NULL,
    sort_order INTEGER NOT NULL,
    is_default INTEGER NOT NULL,
    created_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL,
    definition_json TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_dashboards_order ON dashboards (sort_order, name);

CREATE TABLE IF NOT EXISTS span_rollups (
    id TEXT PRIMARY KEY,
    resolution_seconds INTEGER NOT NULL,
    bucket_utc TEXT NOT NULL,
    service_name TEXT NOT NULL,
    environment TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    is_entry INTEGER NOT NULL,
    kind INTEGER NOT NULL,
    category TEXT NOT NULL,
    name TEXT NOT NULL,
    dependency_type TEXT NOT NULL,
    dependency_system TEXT NOT NULL,
    dependency_target TEXT NOT NULL,
    dependency_name TEXT NOT NULL,
    status_code INTEGER NOT NULL,
    error_type TEXT NOT NULL,
    call_count INTEGER NOT NULL,
    error_count INTEGER NOT NULL,
    sum_duration_ms REAL NOT NULL,
    max_duration_ms REAL NOT NULL,
    sum_memory_bytes INTEGER NOT NULL,
    histogram TEXT NOT NULL
) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS ix_span_rollups_bucket ON span_rollups (resolution_seconds, bucket_utc);

CREATE TABLE IF NOT EXISTS users (
    id TEXT PRIMARY KEY,
    username TEXT NOT NULL UNIQUE COLLATE NOCASE,
    display_name TEXT NOT NULL,
    password_hash TEXT NOT NULL,
    password_salt TEXT NOT NULL,
    role INTEGER NOT NULL,
    is_root INTEGER NOT NULL,
    is_active INTEGER NOT NULL,
    all_services_access INTEGER NOT NULL DEFAULT 1,
    allowed_services_json TEXT NOT NULL DEFAULT '[]',
    created_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL,
    last_login_at_utc TEXT NULL
);
CREATE INDEX IF NOT EXISTS ix_users_username ON users (username COLLATE NOCASE);

CREATE TABLE IF NOT EXISTS audit_logs (
    id TEXT PRIMARY KEY,
    timestamp_utc TEXT NOT NULL,
    username TEXT NOT NULL,
    role TEXT NOT NULL,
    action TEXT NOT NULL,
    target TEXT NOT NULL,
    details TEXT NOT NULL,
    ip_address TEXT NOT NULL,
    success INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_audit_ts ON audit_logs (timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_audit_user_ts ON audit_logs (username COLLATE NOCASE, timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_audit_action_ts ON audit_logs (action COLLATE NOCASE, timestamp_utc DESC);

CREATE TABLE IF NOT EXISTS notification_settings (
    id TEXT PRIMARY KEY,
    updated_at_utc TEXT NOT NULL,
    payload_json TEXT NOT NULL
);
";

    // Trace and span ids are random. An index on them alone touches another page for nearly every row, so that a file of some hundred
    // thousand rows takes only about two thousand inserts per second. With a time slot of ten seconds in front, all inserts hit the
    // small part of the index that belongs to the current slot, and a lookup probes each slot once.
    private const string TelemetryTablesSql = @"
CREATE TABLE IF NOT EXISTS traces (
    slot INTEGER NOT NULL,
    span_id TEXT NOT NULL,
    trace_id TEXT NOT NULL,
    parent_span_id TEXT NOT NULL,
    service_name TEXT NOT NULL,
    environment TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    operation_name TEXT NOT NULL,
    category TEXT NOT NULL,
    endpoint TEXT NOT NULL,
    http_status_code INTEGER NULL,
    start_timestamp_utc TEXT NOT NULL,
    duration_ms REAL NOT NULL,
    memory_allocated_bytes INTEGER NOT NULL,
    gen0 INTEGER NOT NULL,
    gen1 INTEGER NOT NULL,
    gen2 INTEGER NOT NULL,
    has_error INTEGER NOT NULL,
    exception_message TEXT NOT NULL,
    search_text TEXT NOT NULL DEFAULT '',
    kind INTEGER NOT NULL DEFAULT 0,
    is_entry INTEGER NOT NULL DEFAULT 0,
    dependency_system TEXT NOT NULL DEFAULT '',
    dependency_target TEXT NOT NULL DEFAULT '',
    payload_json BLOB NOT NULL,
    PRIMARY KEY (slot, span_id)
);

CREATE TABLE IF NOT EXISTS logs (
    id TEXT PRIMARY KEY,
    slot INTEGER NOT NULL DEFAULT 0,
    timestamp_utc TEXT NOT NULL,
    severity INTEGER NOT NULL,
    category TEXT NOT NULL,
    event_id INTEGER NOT NULL,
    service_name TEXT NOT NULL,
    environment TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    trace_id TEXT NOT NULL,
    span_id TEXT NOT NULL,
    correlation_id TEXT NOT NULL,
    endpoint TEXT NOT NULL,
    message TEXT NOT NULL,
    has_error INTEGER NOT NULL,
    exception_type TEXT NOT NULL,
    exception_message TEXT NOT NULL,
    search_text TEXT NOT NULL DEFAULT '',
    payload_json BLOB NOT NULL
);

CREATE TABLE IF NOT EXISTS metrics (
    id TEXT PRIMARY KEY,
    timestamp_utc TEXT NOT NULL,
    name TEXT NOT NULL,
    metric_type INTEGER NOT NULL,
    value REAL NOT NULL,
    unit TEXT NOT NULL,
    service_name TEXT NOT NULL,
    environment TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    payload_json BLOB NOT NULL
);

CREATE TABLE IF NOT EXISTS runtime_snapshots (
    id TEXT PRIMARY KEY,
    timestamp_utc TEXT NOT NULL,
    service_name TEXT NOT NULL,
    environment TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    cpu_percent REAL NOT NULL,
    working_set_bytes INTEGER NOT NULL,
    managed_heap_bytes INTEGER NOT NULL,
    payload_json BLOB NOT NULL
);
";

    private const string TelemetryIndexesSql = @"
CREATE INDEX IF NOT EXISTS ix_traces_ts ON traces (start_timestamp_utc);
CREATE INDEX IF NOT EXISTS ix_traces_slot_trace ON traces (slot, trace_id);
CREATE INDEX IF NOT EXISTS ix_traces_entry_ts ON traces (is_entry, start_timestamp_utc);
CREATE INDEX IF NOT EXISTS ix_traces_category_ts ON traces (category COLLATE NOCASE, start_timestamp_utc);
CREATE INDEX IF NOT EXISTS ix_traces_service_ts ON traces (service_name COLLATE NOCASE, start_timestamp_utc);
CREATE INDEX IF NOT EXISTS ix_traces_err_ts ON traces (has_error, start_timestamp_utc);
CREATE INDEX IF NOT EXISTS ix_logs_ts ON logs (timestamp_utc);
CREATE INDEX IF NOT EXISTS ix_logs_slot_trace ON logs (slot, trace_id);
CREATE INDEX IF NOT EXISTS ix_logs_sev_ts ON logs (severity, timestamp_utc);
CREATE INDEX IF NOT EXISTS ix_logs_service_ts ON logs (service_name COLLATE NOCASE, timestamp_utc);
CREATE INDEX IF NOT EXISTS ix_metrics_name_time ON metrics (name COLLATE NOCASE, timestamp_utc);
CREATE INDEX IF NOT EXISTS ix_metrics_ts ON metrics (timestamp_utc);
CREATE INDEX IF NOT EXISTS ix_runtime_ts ON runtime_snapshots (timestamp_utc);
";

    /// <summary>Indexes of files whose tables were created by an earlier version.</summary>
    private const string LegacyTelemetryIndexesSql = @"
CREATE INDEX IF NOT EXISTS ix_traces_ts ON traces (start_timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_traces_trace_id ON traces (trace_id);
CREATE INDEX IF NOT EXISTS ix_traces_entry_ts ON traces (is_entry, start_timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_traces_category_ts ON traces (category COLLATE NOCASE, start_timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_traces_service_ts ON traces (service_name COLLATE NOCASE, start_timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_traces_err_ts ON traces (has_error, start_timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_logs_ts ON logs (timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_logs_sev_ts ON logs (severity, timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_logs_trace ON logs (trace_id);
CREATE INDEX IF NOT EXISTS ix_logs_service_ts ON logs (service_name COLLATE NOCASE, timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_metrics_name_time ON metrics (name COLLATE NOCASE, timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_metrics_ts ON metrics (timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_runtime_ts ON runtime_snapshots (timestamp_utc DESC);
DROP INDEX IF EXISTS ix_logs_svc_ts;
DROP INDEX IF EXISTS ix_metrics_name_ts;
DROP INDEX IF EXISTS ix_runtime_svc_ts;
";
}
