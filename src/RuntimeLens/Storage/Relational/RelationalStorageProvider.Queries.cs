#if NET8_0_OR_GREATER
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using RuntimeLens.Exporters;
using RuntimeLens.Tracing;

namespace RuntimeLens.Storage.Relational;

public abstract partial class RelationalStorageProvider
{
    public async ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesAsync(int limit = 100, int offset = 0, CancellationToken cancellationToken = default)
        => await ReadTracesAsync($"SELECT payload_json FROM {TableName(RelationalSchema.Traces)} ORDER BY start_timestamp_utc DESC" + Dialect.Page(Math.Clamp(limit, 1, 10_000), Math.Max(0, offset)), null, cancellationToken).ConfigureAwait(false);

    public async ValueTask<PagedQueryResult<TraceSnapshot>> QueryTracesAsync(TraceQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        var options = queryOptions ?? new TraceQueryOptions();
        var entriesOnly = TelemetryFilters.ListsEntriesOnly(options);
        var result = await QueryAsync(entriesOnly).ConfigureAwait(false);
        // Show standalone operations when no unit of work matches, for example in console applications.
        return entriesOnly && result.TotalCount == 0 ? await QueryAsync(false).ConfigureAwait(false) : result;

        async Task<PagedQueryResult<TraceSnapshot>> QueryAsync(bool entries)
        {
            var page = await QueryPageAsync(RelationalSchema.Traces, TelemetryFilters.TraceSortColumn(options.SortBy), options.SortDescending, TelemetryFilters.Traces(Dialect, options, entries), options.Page, options.PageSize, RuntimeLensJsonContext.Default.TraceSnapshot, cancellationToken).ConfigureAwait(false);
            foreach (var span in page.Items) TelemetryNormalizer.Normalize(span);
            return page;
        }
    }

    public async ValueTask<PagedQueryResult<LogRecord>> QueryLogsAsync(LogQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        var options = queryOptions ?? new LogQueryOptions();
        return await QueryPageAsync(RelationalSchema.Logs, TelemetryFilters.LogSortColumn(options.SortBy), options.SortDescending, TelemetryFilters.Logs(Dialect, options), options.Page, options.PageSize, RuntimeLensJsonContext.Default.LogRecord, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PagedQueryResult<T>> QueryPageAsync<T>(SqlTable table, string sortColumn, bool descending, SqlFilter filter, int pageNumber, int requestedSize, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken) where T : class
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        var page = Math.Max(1, pageNumber);
        var pageSize = TraceQueryEngine.ClampPageSize(requestedSize);
        var offset = (int)Math.Min(int.MaxValue - pageSize, (page - 1L) * pageSize);
        var direction = descending ? "DESC" : "ASC";
        var order = sortColumn == table.TimeColumn ? $"{sortColumn} {direction}, {table.Key}" : $"{sortColumn} {direction}, {table.TimeColumn} DESC, {table.Key}";

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var total = await CountAsync(connection, table, filter, cancellationToken).ConfigureAwait(false);
        var items = total == 0
            ? []
            : await ReadPayloadsAsync(connection, $"SELECT payload_json FROM {TableName(table)}{filter.Sql} ORDER BY {order}" + Dialect.Page(pageSize, offset), filter, typeInfo, cancellationToken).ConfigureAwait(false);
        return new PagedQueryResult<T> { Items = items, TotalCount = Math.Min(total, MaxCountedRows), IsTotalCapped = total > MaxCountedRows, Page = page, PageSize = pageSize };
    }

    public async ValueTask<TraceSnapshot?> GetTraceByIdAsync(string traceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(traceId)) return null;

        var filter = new SqlFilter(Dialect);
        var bySpan = filter.Id("span_id", traceId);
        filter.Add($"({bySpan} OR {filter.Id("trace_id", traceId)})");
        // An exact span wins, then the origin of the trace, then the earliest entry point.
        var rows = await ReadTracesAsync($"""
            SELECT payload_json FROM {TableName(RelationalSchema.Traces)}{filter.Sql}
            ORDER BY CASE WHEN {bySpan} THEN 0 WHEN is_entry = 1 AND parent_span_id IS NULL THEN 1 WHEN is_entry = 1 THEN 2 ELSE 3 END, start_timestamp_utc{Dialect.Page(1, 0)}
            """, filter, cancellationToken).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    public async ValueTask<IReadOnlyList<TraceSnapshot>> GetTraceSpansAsync(string traceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(traceId)) return [];
        var filter = new SqlFilter(Dialect);
        filter.Add(filter.Id("trace_id", traceId));
        return await ReadTracesAsync($"SELECT payload_json FROM {TableName(RelationalSchema.Traces)}{filter.Sql} ORDER BY start_timestamp_utc" + Dialect.Page(10_000, 0), filter, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesInRangeAsync(DateTime? fromUtc, DateTime? toUtc, string? serviceName = null, string? environment = null, string? instanceId = null, int limit = 5000, CancellationToken cancellationToken = default)
    {
        var filter = TelemetryFilters.Scope(new SqlFilter(Dialect), "start_timestamp_utc", fromUtc, toUtc, serviceName, environment, instanceId);
        return await ReadTracesAsync($"SELECT payload_json FROM {TableName(RelationalSchema.Traces)}{filter.Sql} ORDER BY start_timestamp_utc DESC" + Dialect.Page(Math.Clamp(limit, 1, 10_000), 0), filter, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<TraceSnapshot>> SearchTracesAsync(string query, CancellationToken cancellationToken = default)
        => (await QueryTracesAsync(new TraceQueryOptions { Query = query ?? string.Empty, PageSize = 100 }, cancellationToken).ConfigureAwait(false)).Items;

    public async ValueTask<IReadOnlyList<MetricPoint>> QueryMetricsAsync(MetricQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        var options = queryOptions ?? new MetricQueryOptions();
        var filter = TelemetryFilters.Metrics(Dialect, options);
        var rows = await ReadPayloadsAsync($"SELECT payload_json FROM {TableName(RelationalSchema.Metrics)}{filter.Sql} ORDER BY timestamp_utc DESC" + Dialect.Page(Math.Clamp(options.Limit, 1, 5000), 0), filter, RuntimeLensJsonContext.Default.MetricPoint, cancellationToken).ConfigureAwait(false);
        rows.Reverse();
        return rows;
    }

    public ValueTask<IReadOnlyList<string>> GetMetricNamesAsync(CancellationToken cancellationToken = default) => ReadMetricNamesAsync(null, cancellationToken);

    ValueTask<IReadOnlyList<string>> IMetricNameStore.GetMetricNamesAsync(IReadOnlyCollection<string> serviceNames, CancellationToken cancellationToken)
        => ReadMetricNamesAsync(serviceNames, cancellationToken);

    private async ValueTask<IReadOnlyList<string>> ReadMetricNamesAsync(IReadOnlyCollection<string>? serviceNames, CancellationToken cancellationToken)
    {
        var cacheKey = serviceNames is null ? string.Empty : string.Join("\n", serviceNames.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        if (_metricNames.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > DateTime.UtcNow) return cached.Names;

        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        var filter = new SqlFilter(Dialect).Range("timestamp_utc", DateTime.UtcNow.AddDays(-7), null).Services("service_name", serviceNames);
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, $"SELECT DISTINCT name FROM {TableName(RelationalSchema.Metrics)}{filter.Sql}", filter);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) names.Add(reader.GetString(0));

        var result = names.ToList();
        // An empty result is not cached so that the first metrics of a new installation show up immediately.
        if (result.Count > 0)
        {
            if (_metricNames.Count >= MaxCachedMetricScopes) _metricNames.Clear();
            _metricNames[cacheKey] = (DateTime.UtcNow + MetricNameCacheLifetime, result);
        }
        return result;
    }

    public async ValueTask<IReadOnlyList<RuntimeMetricsSnapshot>> GetRuntimeSnapshotsAsync(DateTime? fromUtc, DateTime? toUtc, string? serviceName = null, string? environment = null, string? instanceId = null, int limit = 500, CancellationToken cancellationToken = default)
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        var take = Math.Clamp(limit, 1, 2000);
        var table = TableName(RelationalSchema.RuntimeSnapshots);
        var filter = TelemetryFilters.Scope(new SqlFilter(Dialect), "timestamp_utc", fromUtc, toUtc, serviceName, environment, instanceId);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var stride = 1;
        if (fromUtc.HasValue)
        {
            // Cover the complete requested range by sampling evenly instead of returning only its newest part. Each instance is sampled
            // on its own: with a common pattern, instances that report in turns could be left out completely.
            var total = await CountAsync(connection, RelationalSchema.RuntimeSnapshots, filter, cancellationToken, int.MaxValue).ConfigureAwait(false);
            stride = Math.Max(1, (int)Math.Ceiling((double)total / take));
        }

        var sql = stride == 1
            ? $"SELECT payload_json FROM {table}{filter.Sql} ORDER BY timestamp_utc DESC"
            : $"""
               SELECT s.payload_json FROM (SELECT payload_json, timestamp_utc, ROW_NUMBER() OVER (PARTITION BY service_name, environment, instance_id ORDER BY timestamp_utc DESC) row_position FROM {table}{filter.Sql}) s
               WHERE {Dialect.Modulo("(s.row_position - 1)", stride.ToString(CultureInfo.InvariantCulture))} = 0 ORDER BY s.timestamp_utc DESC
               """;
        var items = await ReadPayloadsAsync(connection, sql + Dialect.Page(stride == 1 ? take : take * 2, 0), filter, RuntimeLensJsonContext.Default.RuntimeMetricsSnapshot, cancellationToken).ConfigureAwait(false);
        items.Reverse();
        return items;
    }

    public async ValueTask<IReadOnlyList<SpanRollup>> QuerySpanRollupsAsync(SpanRollupQuery query, CancellationToken cancellationToken = default)
        => query is null ? [] : await ReadRollupsAsync(query, SpanRollupAggregator.SelectResolution(SqlDialect.ToUtc(query.FromUtc), SqlDialect.ToUtc(query.ToUtc), DateTime.UtcNow), cancellationToken).ConfigureAwait(false);

    private async Task<List<SpanRollup>> ReadRollupsAsync(SpanRollupQuery query, int resolution, CancellationToken cancellationToken)
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        await FlushRollupsAsync(force: true, cancellationToken).ConfigureAwait(false);

        var filter = TelemetryFilters.Rollups(Dialect, query, resolution);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, $"SELECT {string.Join(", ", RelationalSchema.Rollups.Columns.Select(static c => c.Name))} FROM {TableName(RelationalSchema.Rollups)}{filter.Sql}", filter);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var rows = new List<SpanRollup>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new SpanRollup
            {
                Id = reader.GetString(0),
                ResolutionSeconds = ReadInt(reader, 1),
                BucketUtc = ReadTimestamp(reader, 2),
                ServiceName = ReadText(reader, 3),
                Environment = ReadText(reader, 4),
                InstanceId = ReadText(reader, 5),
                IsEntry = ReadInt(reader, 6) != 0,
                Kind = (TelemetrySpanKind)ReadInt(reader, 7),
                Category = ReadText(reader, 8),
                Name = ReadText(reader, 9),
                DependencyType = ReadText(reader, 10),
                DependencySystem = ReadText(reader, 11),
                DependencyTarget = ReadText(reader, 12),
                DependencyName = ReadText(reader, 13),
                StatusCode = ReadInt(reader, 14),
                ErrorType = ReadText(reader, 15),
                Count = ReadLong(reader, 16),
                ErrorCount = ReadLong(reader, 17),
                SumDurationMs = ReadDouble(reader, 18),
                MaxDurationMs = ReadDouble(reader, 19),
                SumMemoryBytes = ReadLong(reader, 20)
            };
            if (reader.GetValue(21) is byte[] histogram) row.Histogram.MergeEncoded(Encoding.ASCII.GetString(histogram));
            rows.Add(row);
        }
        return rows;
    }

    public async ValueTask<IReadOnlyList<HourlyTelemetryRollup>> GetHourlyRollupsAsync(DateTime? fromUtc, DateTime? toUtc, string? serviceName = null, string? environment = null, string? instanceId = null, CancellationToken cancellationToken = default)
    {
        var rows = await ReadRollupsAsync(new SpanRollupQuery
        {
            FromUtc = fromUtc ?? new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            ToUtc = toUtc ?? DateTime.UtcNow.AddHours(1),
            ServiceName = serviceName ?? string.Empty,
            Environment = environment ?? string.Empty,
            InstanceId = instanceId ?? string.Empty
        }, 3600, cancellationToken).ConfigureAwait(false);
        return HourlyRollupConverter.ToHourly(rows, 500.0);
    }

    public async ValueTask<IReadOnlyList<ServiceLink>> GetServiceLinksAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        var table = TableName(RelationalSchema.Traces);
        var filter = new SqlFilter(Dialect).Add("is_entry = 1").Add("parent_span_id IS NOT NULL").Range("start_timestamp_utc", fromUtc, toUtc);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, $"""
            SELECT DISTINCT caller.service_name, callee.service_name, caller.dependency_target, caller.kind
            FROM (SELECT parent_span_id, service_name FROM {table}{filter.Sql} ORDER BY start_timestamp_utc DESC{Dialect.Page(MaxLinkSpans, 0)}) callee
            JOIN {table} caller ON caller.span_id = callee.parent_span_id
            WHERE caller.service_name <> callee.service_name
            """, filter);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var links = new List<ServiceLink>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            links.Add(new ServiceLink { CallerService = ReadText(reader, 0), CalleeService = ReadText(reader, 1), Target = ReadText(reader, 2), CallerKind = (TelemetrySpanKind)ReadInt(reader, 3) });
        }
        return links;
    }

    public async ValueTask StoreAlertAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default)
    {
        if (alert is null) return;
        if (string.IsNullOrEmpty(alert.Id)) alert.Id = Guid.NewGuid().ToString("N");
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await ReplaceAsync(connection, RelationalSchema.Alerts, [ToRow(alert)], cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> UpdateAlertStateAsync(string alertId, AlertState newState, string? acknowledgedBy = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(alertId)) return false;
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        var filter = new SqlFilter(Dialect).Compare("id", "=", alertId.Trim());
        var alert = (await ReadPayloadsAsync(connection, $"SELECT payload_json FROM {TableName(RelationalSchema.Alerts)}{filter.Sql}", filter, RuntimeLensJsonContext.Default.DiagnosticAlert, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        if (alert is null) return false;

        alert.State = newState;
        if (newState == AlertState.Acknowledged)
        {
            alert.AcknowledgedAtUtc = DateTime.UtcNow;
            alert.AcknowledgedBy = acknowledgedBy ?? "dashboard";
        }
        else if (newState == AlertState.Resolved)
        {
            alert.ResolvedAtUtc = DateTime.UtcNow;
        }
        await ReplaceAsync(connection, RelationalSchema.Alerts, [ToRow(alert)], cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<IReadOnlyList<DiagnosticAlert>> QueryAlertsAsync(AlertQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        var options = queryOptions ?? new AlertQueryOptions();
        var filter = TelemetryFilters.Alerts(Dialect, options);
        return await ReadPayloadsAsync($"SELECT payload_json FROM {TableName(RelationalSchema.Alerts)}{filter.Sql} ORDER BY timestamp_utc DESC" + Dialect.Page(TraceQueryEngine.ClampPageSize(options.Limit), 0), filter, RuntimeLensJsonContext.Default.DiagnosticAlert, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<TraceSnapshot>> ReadTracesAsync(string sql, SqlFilter? filter, CancellationToken cancellationToken)
    {
        var spans = await ReadPayloadsAsync(sql, filter, RuntimeLensJsonContext.Default.TraceSnapshot, cancellationToken).ConfigureAwait(false);
        foreach (var span in spans) TelemetryNormalizer.Normalize(span);
        return spans;
    }

    private async Task<List<T>> ReadPayloadsAsync<T>(string sql, SqlFilter? filter, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken) where T : class
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadPayloadsAsync(connection, sql, filter, typeInfo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<T>> ReadPayloadsAsync<T>(DbConnection connection, string sql, SqlFilter? filter, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken) where T : class
    {
        await using var command = CreateCommand(connection, sql, filter);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<T>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (PayloadCodec.Decode(reader.GetValue(0), typeInfo) is { } item) items.Add(item);
        }
        return items;
    }

    /// <summary>Counts matching rows and stops one past <paramref name="maximum"/>.</summary>
    private async Task<int> CountAsync(DbConnection connection, SqlTable table, SqlFilter filter, CancellationToken cancellationToken, int maximum = MaxCountedRows)
    {
        var sql = maximum == int.MaxValue
            ? $"SELECT COUNT(*) FROM {TableName(table)}{filter.Sql}"
            : $"SELECT COUNT(*) FROM (SELECT 1 matched FROM {TableName(table)}{filter.Sql}{Dialect.Limit(maximum + 1)}) counted";
        await using var command = CreateCommand(connection, sql, filter);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    // Servers return different CLR types for the same logical column (for example decimal for Oracle numbers).
    private static string ReadText(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);
    private static int ReadInt(DbDataReader reader, int ordinal) => Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    private static long ReadLong(DbDataReader reader, int ordinal) => Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    private static double ReadDouble(DbDataReader reader, int ordinal) => Convert.ToDouble(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    private static DateTime ReadTimestamp(DbDataReader reader, int ordinal) => SqlDialect.ToUtc(reader.GetDateTime(ordinal));
}
#endif
