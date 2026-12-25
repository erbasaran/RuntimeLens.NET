using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Storage.Relational;

/// <summary>
/// Translates query options into SQL filters. All SQL-based stores share these definitions so that the same dashboard
/// filter returns the same rows regardless of where telemetry is persisted.
/// </summary>
internal static class TelemetryFilters
{
    private static readonly string[] TraceIds = { "trace_id", "span_id" };
    private static readonly string[] TraceText = { "operation_name", "endpoint", "category", "service_name", "exception_message", "search_text" };
    private static readonly string[] LogIds = { "trace_id", "correlation_id" };
    private static readonly string[] LogText = { "message", "category", "endpoint", "exception_type", "exception_message", "search_text" };
    private static readonly string[] AuditText = { "username", "action", "target", "details", "ip_address" };

    /// <summary>
    /// Returns <c>true</c> when the query lists units of work rather than every span.
    /// </summary>
    public static bool ListsEntriesOnly(TraceQueryOptions o)
        => !o.IncludeChildSpans && string.IsNullOrWhiteSpace(o.Query) && string.IsNullOrWhiteSpace(o.Category) && !TraceQueryEngine.HasDependencyFilter(o);

    public static SqlFilter Traces(SqlDialect dialect, TraceQueryOptions o, bool entriesOnly)
    {
        var filter = new SqlFilter(dialect);
        if (entriesOnly) filter.Add("is_entry = 1");
        filter.Range("start_timestamp_utc", o.FromUtc, o.ToUtc)
            .Text("service_name", o.ServiceName)
            .Text("environment", o.Environment)
            .Text("instance_id", o.InstanceId)
            .Services("service_name", o.AllowedServices)
            .Text("category", o.Category)
            .Text("dependency_system", o.DependencySystem)
            .Text("dependency_target", o.DependencyTarget);

        if (!string.IsNullOrWhiteSpace(o.Endpoint))
        {
            var endpoint = o.Endpoint.Trim();
            filter.Add($"({dialect.EqualsText("endpoint", filter.Bind(endpoint))} OR {dialect.Like("operation_name", filter.Bind(dialect.ContainsPattern(endpoint)))})");
        }
        if (!string.IsNullOrWhiteSpace(o.Query)) filter.Search(o.Query, TraceIds, TraceText);
        if (o.OnlySlow) filter.Compare("duration_ms", ">=", o.SlowThresholdMs);
        if (o.OnlyErrors) filter.Add("has_error = 1");
        return filter;
    }

    public static string TraceSortColumn(string? sortBy) => sortBy?.ToLowerInvariant() switch
    {
        "duration" => "duration_ms",
        "memory" => "memory_allocated_bytes",
        _ => "start_timestamp_utc"
    };

    public static SqlFilter Logs(SqlDialect dialect, LogQueryOptions o)
    {
        var filter = new SqlFilter(dialect)
            .Range("timestamp_utc", o.FromUtc, o.ToUtc)
            .Text("service_name", o.ServiceName)
            .Text("environment", o.Environment)
            .Text("instance_id", o.InstanceId)
            .Services("service_name", o.AllowedServices)
            .Contains("category", o.Category)
            .Contains("endpoint", o.Endpoint);

        if (o.Severity.HasValue) filter.Compare("severity", "=", (int)o.Severity.Value);
        else if (o.MinSeverity.HasValue) filter.Compare("severity", ">=", (int)o.MinSeverity.Value);
        if (o.OnlyErrors) filter.Add("has_error = 1");
        if (!string.IsNullOrWhiteSpace(o.TraceId)) filter.Add(filter.Id("trace_id", o.TraceId));
        if (!string.IsNullOrWhiteSpace(o.CorrelationId)) filter.Add(filter.Id("correlation_id", o.CorrelationId));
        if (!string.IsNullOrWhiteSpace(o.Query)) filter.Search(o.Query, LogIds, LogText);
        return filter;
    }

    public static string LogSortColumn(string? sortBy) => sortBy?.ToLowerInvariant() switch
    {
        "severity" => "severity",
        "category" => "category",
        _ => "timestamp_utc"
    };

    public static SqlFilter Metrics(SqlDialect dialect, MetricQueryOptions o)
        => Scope(new SqlFilter(dialect).Text("name", o.Name), "timestamp_utc", o.FromUtc, o.ToUtc, o.ServiceName, o.Environment, o.InstanceId)
            .Services("service_name", o.AllowedServices);

    public static SqlFilter Alerts(SqlDialect dialect, AlertQueryOptions o)
    {
        var filter = Scope(new SqlFilter(dialect), "timestamp_utc", o.FromUtc, o.ToUtc, o.ServiceName, o.Environment, o.InstanceId)
            .Services("service_name", o.AllowedServices)
            .Text("rule_id", o.RuleId);
        if (o.State.HasValue) filter.Compare("state", "=", (int)o.State.Value);
        if (o.Severity.HasValue) filter.Compare("severity", "=", (int)o.Severity.Value);
        return filter;
    }

    public static SqlFilter Audit(SqlDialect dialect, AuditQueryOptions o)
    {
        var filter = new SqlFilter(dialect).Range("timestamp_utc", o.FromUtc, o.ToUtc).Text("username", o.Username).Text("action", o.Action);
        if (!string.IsNullOrWhiteSpace(o.Query)) filter.Search(o.Query, Array.Empty<string>(), AuditText);
        return filter;
    }

    public static SqlFilter Rollups(SqlDialect dialect, SpanRollupQuery o, int resolution)
    {
        var filter = new SqlFilter(dialect).Compare("resolution_seconds", "=", resolution);
        return Scope(filter, "bucket_utc", Analytics.SpanRollupAggregator.FloorToBucket(SqlDialect.ToUtc(o.FromUtc), resolution), o.ToUtc, o.ServiceName, o.Environment, o.InstanceId)
            .Services("service_name", o.AllowedServices);
    }

    public static SqlFilter Scope(SqlFilter filter, string timeColumn, DateTime? fromUtc, DateTime? toUtc, string? service, string? environment, string? instance)
        => filter.Range(timeColumn, fromUtc, toUtc).Text("service_name", service).Text("environment", environment).Text("instance_id", instance);
}
