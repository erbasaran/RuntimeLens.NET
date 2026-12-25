using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Data.Sqlite;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using RuntimeLens.Exporters;
using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.SQLite;

public sealed partial class SqliteStorageProvider
{
    /// <summary>Deepest position reachable when a page is sorted by something other than time across several partitions.</summary>
    private const int MaxMergeDepth = 50_000;

    /// <summary>Longest time a message waits in its queue and is still connected to its producer on the topology map.</summary>
    private static readonly TimeSpan MaxQueueTime = TimeSpan.FromHours(1);

    /// <summary>Upper bound of inbound spans examined per partition when resolving service links.</summary>
    private const int MaxLinkSpans = 20_000;

    public ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesAsync(int limit = 100, int offset = 0, CancellationToken cancellationToken = default)
    {
        var take = Math.Max(1, Math.Min(10_000, limit));
        var skip = Math.Max(0, offset);
        var results = new List<TraceSnapshot>();
        if (_disposed) return new(results);

        foreach (var partition in ResolvePartitions(null, null))
        {
            if (results.Count >= take) break;
            using var conn = OpenPartition(partition);
            if (skip > 0)
            {
                var count = (int)ScalarLong(conn, "SELECT COUNT(1) FROM traces;");
                if (count <= skip)
                {
                    skip -= count;
                    continue;
                }
            }

            results.AddRange(ReadTraces(conn, "SELECT payload_json FROM traces ORDER BY start_timestamp_utc DESC" + SqliteDialect.Instance.Page(take - results.Count, skip), null, cancellationToken));
            skip = 0;
        }

        return new(results);
    }

    public ValueTask<PagedQueryResult<TraceSnapshot>> QueryTracesAsync(TraceQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        var options = queryOptions ?? new TraceQueryOptions();
        if (_disposed) return new(new PagedQueryResult<TraceSnapshot>());

        var entriesOnly = TelemetryFilters.ListsEntriesOnly(options);
        var result = Query(entriesOnly);
        // Show standalone operations when no unit of work matches, for example in console applications.
        return new(entriesOnly && result.TotalCount == 0 ? Query(false) : result);

        PagedQueryResult<TraceSnapshot> Query(bool entries)
        {
            var page = QueryPage(
                "traces", "start_timestamp_utc", TelemetryFilters.TraceSortColumn(options.SortBy), options.SortDescending,
                TelemetryFilters.Traces(SqliteDialect.Instance, options, entries), options.FromUtc, options.ToUtc, options.Page, options.PageSize,
                RuntimeLensJsonContext.Default.TraceSnapshot, cancellationToken);
            foreach (var span in page.Items)
            {
                TelemetryNormalizer.Normalize(span);
                // The user is likely to open one of them next.
                if (_partitioned) TrackTraceDay(span.TraceId, DayKey(SqlDialect.ToUtc(span.StartTimestampUtc)));
            }
            return page;
        }
    }

    public ValueTask<PagedQueryResult<LogRecord>> QueryLogsAsync(LogQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        var options = queryOptions ?? new LogQueryOptions();
        if (_disposed) return new(new PagedQueryResult<LogRecord>());
        return new(QueryPage(
            "logs", "timestamp_utc", TelemetryFilters.LogSortColumn(options.SortBy), options.SortDescending,
            TelemetryFilters.Logs(SqliteDialect.Instance, options), options.FromUtc, options.ToUtc, options.Page, options.PageSize,
            RuntimeLensJsonContext.Default.LogRecord, cancellationToken, traceIndex: string.IsNullOrWhiteSpace(options.TraceId) ? null : "ix_logs_slot_trace"));
    }

    // traceIndex: index to use when the filter selects a single trace.
    private PagedQueryResult<T> QueryPage<T>(
        string tableName, string timeColumn, string sortColumn, bool descending, SqlFilter filter, DateTime? fromUtc, DateTime? toUtc,
        int pageNumber, int requestedSize, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken, string? traceIndex = null) where T : class
    {
        var page = Math.Max(1, pageNumber);
        var pageSize = TraceQueryEngine.ClampPageSize(requestedSize);
        var offset = (int)Math.Min(int.MaxValue - pageSize, (page - 1L) * pageSize);
        var direction = descending ? "DESC" : "ASC";
        var partitions = ResolvePartitions(fromUtc, toUtc, newestFirst: descending);
        var items = new List<T>();
        var total = 0;

        (string Table, string Where) Source(PartitionEntry partition) => traceIndex != null && partition.HasTimeSlots
            ? ($"{tableName} INDEXED BY {traceIndex}", filter.Sql + " AND " + SlotCondition(partition, fromUtc, toUtc))
            : (tableName, filter.Sql);

        if (sortColumn == timeColumn || partitions.Count == 1)
        {
            // Partitions are already in time order, so complete partitions can be skipped by their row count.
            var order = sortColumn == timeColumn ? $"{timeColumn} {direction}" : $"{sortColumn} {direction}, {timeColumn} DESC";
            var skip = offset;
            foreach (var partition in partitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var conn = OpenPartition(partition);
                var (table, where) = Source(partition);
                var count = Count(conn, table, where, filter);
                total += count;
                if (items.Count >= pageSize) continue;
                if (skip >= count)
                {
                    skip -= count;
                    continue;
                }

                using var cmd = CreateCommand(conn, $"SELECT payload_json FROM {table}{where} ORDER BY {order}" + SqliteDialect.Instance.Page(pageSize - items.Count, skip), filter);
                items.AddRange(ReadPayloads(cmd, typeInfo, cancellationToken));
                skip = 0;
            }
        }
        else
        {
            // Merge sort keys of all partitions first and load payloads only for the requested page.
            var depth = Math.Min(MaxMergeDepth, offset + pageSize);
            var keys = new List<(object Value, string Time, PartitionEntry Partition, long RowId)>();
            foreach (var partition in partitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var conn = OpenPartition(partition);
                var (table, where) = Source(partition);
                var count = Count(conn, table, where, filter);
                total += count;
                if (count == 0) continue;

                using var cmd = CreateCommand(conn, $"SELECT {sortColumn}, {timeColumn}, rowid FROM {table}{where} ORDER BY {sortColumn} {direction}, {timeColumn} DESC" + SqliteDialect.Instance.Page(depth, 0), filter);
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) keys.Add((reader.GetValue(0), reader.GetString(1), partition, reader.GetInt64(2)));
            }

            keys.Sort((a, b) =>
            {
                var result = a.Value is string text ? string.Compare(text, (string)b.Value, StringComparison.OrdinalIgnoreCase) : Comparer<object>.Default.Compare(a.Value, b.Value);
                if (result != 0) return descending ? -result : result;
                return string.CompareOrdinal(b.Time, a.Time);
            });

            var selected = keys.Skip(offset).Take(pageSize).ToList();
            var loaded = new Dictionary<(PartitionEntry, long), T>();
            foreach (var group in selected.GroupBy(k => k.Partition))
            {
                using var conn = OpenPartition(group.Key);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT payload_json FROM {tableName} WHERE rowid = $rowid;";
                var rowId = cmd.Parameters.Add("$rowid", SqliteType.Integer);
                foreach (var key in group)
                {
                    rowId.Value = key.RowId;
                    if (PayloadCodec.Decode(cmd.ExecuteScalar(), typeInfo) is { } item) loaded[(key.Partition, key.RowId)] = item;
                }
            }

            foreach (var key in selected)
            {
                if (loaded.TryGetValue((key.Partition, key.RowId), out var item)) items.Add(item);
            }
        }

        return new PagedQueryResult<T> { Items = items, TotalCount = total, Page = page, PageSize = pageSize };
    }

    public ValueTask<TraceSnapshot?> GetTraceByIdAsync(string traceId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(traceId)) return default;

        var bySpan = new SqlFilter(SqliteDialect.Instance);
        bySpan.Add(bySpan.Id("span_id", traceId));
        var byTrace = new SqlFilter(SqliteDialect.Instance);
        byTrace.Add(byTrace.Id("trace_id", traceId));

        foreach (var partition in PartitionsForTrace(traceId))
        {
            using var conn = OpenPartition(partition);
            var slots = partition.HasTimeSlots ? " AND " + SlotCondition(partition) : string.Empty;

            // An exact span wins, then the origin of the trace, then the earliest entry point.
            var rows = ReadTraces(conn, $"SELECT payload_json FROM traces{bySpan.Sql}{slots} LIMIT 1;", bySpan, cancellationToken);
            if (rows.Count == 0)
            {
                rows = ReadTraces(conn, $@"SELECT payload_json FROM traces{byTrace.Sql}{slots}
ORDER BY CASE WHEN is_entry = 1 AND parent_span_id = '' THEN 1 WHEN is_entry = 1 THEN 2 ELSE 3 END, start_timestamp_utc LIMIT 1;", byTrace, cancellationToken);
            }
            if (rows.Count > 0) return new(rows[0]);
        }
        return default;
    }

    public ValueTask<IReadOnlyList<TraceSnapshot>> GetTraceSpansAsync(string traceId, CancellationToken cancellationToken = default)
    {
        var spans = new List<TraceSnapshot>();
        if (_disposed || string.IsNullOrWhiteSpace(traceId)) return new(spans);

        var filter = new SqlFilter(SqliteDialect.Instance);
        filter.Add(filter.Id("trace_id", traceId));
        DateTime? foundDay = null;
        foreach (var partition in PartitionsForTrace(traceId))
        {
            // A trace spans at most two neighbouring days.
            if (foundDay.HasValue && partition.DayKey.Length > 0 && Math.Abs((partition.DayUtc - foundDay.Value).TotalDays) > 1) continue;

            using var conn = OpenPartition(partition);
            var source = partition.HasTimeSlots ? $"traces INDEXED BY ix_traces_slot_trace{filter.Sql} AND {SlotCondition(partition)}" : $"traces{filter.Sql}";
            var rows = ReadTraces(conn, $"SELECT payload_json FROM {source} ORDER BY start_timestamp_utc;", filter, cancellationToken);
            if (rows.Count == 0) continue;
            spans.AddRange(rows);

            var earliest = SqlDialect.ToUtc(rows[0].StartTimestampUtc);
            var latest = SqlDialect.ToUtc(rows[rows.Count - 1].StartTimestampUtc);
            if (earliest.Hour > 0 && latest.Hour < 23) break;
            foundDay = partition.DayUtc;
        }

        spans.Sort((a, b) => a.StartTimestampUtc.CompareTo(b.StartTimestampUtc));
        return new(spans);
    }

    private static readonly string AllSlots = SlotList(0, LastSlot);

    /// <summary>Restricts the leading column of the id indexes, so that a lookup probes every slot that can contain the id.</summary>
    private static string SlotCondition(PartitionEntry partition, DateTime? fromUtc = null, DateTime? toUtc = null)
    {
        // A file without a day contains the same slots of many days.
        if (partition.DayKey.Length == 0) return AllSlots;

        var first = fromUtc.HasValue && SqlDialect.ToUtc(fromUtc.Value) is var from && from.Date == partition.DayUtc ? GetSlot(from) : 0;
        var last = toUtc.HasValue && SqlDialect.ToUtc(toUtc.Value) is var to && to.Date == partition.DayUtc ? GetSlot(to) : LastSlot;
        return first == 0 && last == LastSlot ? AllSlots : SlotList(first, last);
    }

    private static string SlotList(int first, int last)
        => "slot IN (" + string.Join(",", Enumerable.Range(first, Math.Max(1, last - first + 1)).Select(s => s.ToString(CultureInfo.InvariantCulture))) + ")";

    /// <summary>All partitions, starting with the day the trace is known to have been written to.</summary>
    private IEnumerable<PartitionEntry> PartitionsForTrace(string traceId)
    {
        var partitions = ResolvePartitions(null, null);
        if (_traceDayCache.TryGetValue(traceId.Trim(), out var day))
        {
            var index = partitions.FindIndex(p => p.DayKey == day);
            if (index > 0)
            {
                var known = partitions[index];
                partitions.RemoveAt(index);
                partitions.Insert(0, known);
            }
        }
        return partitions;
    }

    public ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesInRangeAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        string? serviceName = null,
        string? environment = null,
        string? instanceId = null,
        int limit = 5000,
        CancellationToken cancellationToken = default)
    {
        var filter = TelemetryFilters.Scope(new SqlFilter(SqliteDialect.Instance), "start_timestamp_utc", fromUtc, toUtc, serviceName, environment, instanceId);
        var rows = ReadNewest("traces", "start_timestamp_utc", filter, fromUtc, toUtc, Math.Max(1, Math.Min(10_000, limit)), RuntimeLensJsonContext.Default.TraceSnapshot, cancellationToken);
        foreach (var span in rows) TelemetryNormalizer.Normalize(span);
        return new(rows);
    }

    public async ValueTask<IReadOnlyList<TraceSnapshot>> SearchTracesAsync(string query, CancellationToken cancellationToken = default)
        => (await QueryTracesAsync(new TraceQueryOptions { Query = query ?? string.Empty, PageSize = 100 }, cancellationToken).ConfigureAwait(false)).Items;

    public ValueTask<IReadOnlyList<MetricPoint>> QueryMetricsAsync(MetricQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        var options = queryOptions ?? new MetricQueryOptions();
        var rows = ReadNewest(
            "metrics", "timestamp_utc", TelemetryFilters.Metrics(SqliteDialect.Instance, options), options.FromUtc, options.ToUtc,
            Math.Max(1, Math.Min(5000, options.Limit)), RuntimeLensJsonContext.Default.MetricPoint, cancellationToken);
        rows.Reverse();
        return new(rows);
    }

    public ValueTask<IReadOnlyList<string>> GetMetricNamesAsync(CancellationToken cancellationToken = default) => ReadMetricNames(null, cancellationToken);

    ValueTask<IReadOnlyList<string>> IMetricNameStore.GetMetricNamesAsync(IReadOnlyCollection<string> serviceNames, CancellationToken cancellationToken)
        => ReadMetricNames(serviceNames, cancellationToken);

    private ValueTask<IReadOnlyList<string>> ReadMetricNames(IReadOnlyCollection<string>? serviceNames, CancellationToken cancellationToken)
    {
        var filter = new SqlFilter(SqliteDialect.Instance).Services("service_name", serviceNames);
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_disposed) return new(Array.Empty<string>());

        // One month is enough to discover active metrics.
        foreach (var partition in ResolvePartitions(null, null).Take(31))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var conn = OpenPartition(partition);
            using var cmd = CreateCommand(conn, $"SELECT DISTINCT name COLLATE NOCASE FROM metrics{filter.Sql};", filter);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) names.Add(reader.GetString(0));
        }
        return new(names.ToList());
    }

    public ValueTask<IReadOnlyList<RuntimeMetricsSnapshot>> GetRuntimeSnapshotsAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        string? serviceName = null,
        string? environment = null,
        string? instanceId = null,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        var take = Math.Max(1, Math.Min(2000, limit));
        var filter = TelemetryFilters.Scope(new SqlFilter(SqliteDialect.Instance), "timestamp_utc", fromUtc, toUtc, serviceName, environment, instanceId);
        var items = new List<RuntimeMetricsSnapshot>();
        if (_disposed) return new(items);

        var partitions = ResolvePartitions(fromUtc, toUtc);
        var stride = 1;
        if (fromUtc.HasValue)
        {
            // Cover the complete requested range by sampling evenly instead of returning only its newest part. Each instance is sampled
            // on its own: with a common pattern, instances that report in turns could be left out completely.
            var total = 0;
            foreach (var partition in partitions)
            {
                using var conn = OpenPartition(partition);
                total += Count(conn, "runtime_snapshots", filter);
            }
            stride = Math.Max(1, (int)Math.Ceiling((double)total / take));
            if (stride > 1) take *= 2; // Rounding adds up to one row per instance and day
        }

        foreach (var partition in partitions)
        {
            if (items.Count >= take) break;
            cancellationToken.ThrowIfCancellationRequested();
            using var conn = OpenPartition(partition);
            var source = stride == 1
                ? $"SELECT payload_json FROM runtime_snapshots{filter.Sql} ORDER BY timestamp_utc DESC"
                : $@"SELECT payload_json FROM (SELECT payload_json, timestamp_utc, ROW_NUMBER() OVER (PARTITION BY service_name, environment, instance_id ORDER BY timestamp_utc DESC) AS position FROM runtime_snapshots{filter.Sql})
WHERE (position - 1) % {stride.ToString(CultureInfo.InvariantCulture)} = 0 ORDER BY timestamp_utc DESC";
            using var cmd = CreateCommand(conn, source + SqliteDialect.Instance.Page(take - items.Count, 0), filter);
            items.AddRange(ReadPayloads(cmd, RuntimeLensJsonContext.Default.RuntimeMetricsSnapshot, cancellationToken));
        }

        items.Reverse();
        return new(items);
    }

    public async ValueTask<IReadOnlyList<SpanRollup>> QuerySpanRollupsAsync(SpanRollupQuery query, CancellationToken cancellationToken = default)
    {
        if (_disposed || query is null) return Array.Empty<SpanRollup>();
        return await ReadRollupsAsync(query, SpanRollupAggregator.SelectResolution(SqlDialect.ToUtc(query.FromUtc), SqlDialect.ToUtc(query.ToUtc), DateTime.UtcNow), cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<List<SpanRollup>> ReadRollupsAsync(SpanRollupQuery query, int resolution, CancellationToken cancellationToken)
    {
        await FlushRollupsAsync(force: true, cancellationToken).ConfigureAwait(false);

        var filter = TelemetryFilters.Rollups(SqliteDialect.Instance, query, resolution);
        using var conn = OpenMetaConnection();
        using var cmd = CreateCommand(conn, $@"
SELECT id, bucket_utc, service_name, environment, instance_id, is_entry, kind, category, name, dependency_type, dependency_system, dependency_target,
       dependency_name, status_code, error_type, call_count, error_count, sum_duration_ms, max_duration_ms, sum_memory_bytes, histogram
FROM span_rollups{filter.Sql};", filter);
        using var reader = cmd.ExecuteReader();
        var rows = new List<SpanRollup>();
        while (reader.Read())
        {
            if (rows.Count % 1000 == 0) cancellationToken.ThrowIfCancellationRequested();
            var row = new SpanRollup
            {
                Id = reader.GetString(0),
                ResolutionSeconds = resolution,
                BucketUtc = ParseUtc(reader.GetString(1)),
                ServiceName = reader.GetString(2),
                Environment = reader.GetString(3),
                InstanceId = reader.GetString(4),
                IsEntry = reader.GetInt32(5) != 0,
                Kind = (TelemetrySpanKind)reader.GetInt32(6),
                Category = reader.GetString(7),
                Name = reader.GetString(8),
                DependencyType = reader.GetString(9),
                DependencySystem = reader.GetString(10),
                DependencyTarget = reader.GetString(11),
                DependencyName = reader.GetString(12),
                StatusCode = reader.GetInt32(13),
                ErrorType = reader.GetString(14),
                Count = reader.GetInt64(15),
                ErrorCount = reader.GetInt64(16),
                SumDurationMs = reader.GetDouble(17),
                MaxDurationMs = reader.GetDouble(18),
                SumMemoryBytes = reader.GetInt64(19)
            };
            row.Histogram.MergeEncoded(reader.GetString(20));
            rows.Add(row);
        }
        return rows;
    }

    public async ValueTask<IReadOnlyList<HourlyTelemetryRollup>> GetHourlyRollupsAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        string? serviceName = null,
        string? environment = null,
        string? instanceId = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<HourlyTelemetryRollup>();
        var query = new SpanRollupQuery
        {
            FromUtc = fromUtc ?? new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            ToUtc = toUtc ?? DateTime.UtcNow.AddHours(1),
            ServiceName = serviceName ?? string.Empty,
            Environment = environment ?? string.Empty,
            InstanceId = instanceId ?? string.Empty
        };
        return HourlyRollupConverter.ToHourly(await ReadRollupsAsync(query, 3600, cancellationToken).ConfigureAwait(false), _options.SlowThresholdMs > 0 ? _options.SlowThresholdMs : 500.0);
    }

    public ValueTask<IReadOnlyList<ServiceLink>> GetServiceLinksAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var links = new Dictionary<(string, string, string), ServiceLink>();
        if (_disposed) return new(Array.Empty<ServiceLink>());

        var filter = new SqlFilter(SqliteDialect.Instance).Add("is_entry = 1").Add("parent_span_id <> ''").Range("start_timestamp_utc", fromUtc, toUtc);
        foreach (var partition in ResolvePartitions(fromUtc, toUtc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var conn = OpenPartition(partition);
            var limit = MaxLinkSpans.ToString(CultureInfo.InvariantCulture);
            string Callees(string columns) => $"SELECT {columns} FROM traces{filter.Sql} ORDER BY start_timestamp_utc DESC LIMIT {limit}";
            const string Links = @"
SELECT DISTINCT caller.service_name, callee.service_name, caller.dependency_target, caller.kind
FROM callee CROSS JOIN {0} AS caller ON caller.span_id = callee.parent_span_id
WHERE caller.service_name <> callee.service_name";

            // A request arrives shortly after its caller has started it, also with slightly different clocks. A message can wait in its
            // queue for a while, so messages are matched with all producers of the period instead.
            var sql = !partition.HasTimeSlots
                ? $"WITH callee AS ({Callees("parent_span_id, service_name")}){string.Format(CultureInfo.InvariantCulture, Links, "traces")};"
                : $@"WITH callee AS MATERIALIZED ({Callees("parent_span_id, service_name, slot, kind")}),
producer AS MATERIALIZED (SELECT span_id, service_name, dependency_target, kind FROM traces
    WHERE category = '{TelemetryCategories.Messaging}' COLLATE NOCASE AND start_timestamp_utc >= $producedFrom AND start_timestamp_utc <= $producedTo AND kind = {(int)TelemetrySpanKind.Producer}
    ORDER BY start_timestamp_utc DESC LIMIT {limit}){string.Format(CultureInfo.InvariantCulture, Links, "traces")} AND callee.kind <> {(int)TelemetrySpanKind.Consumer} AND caller.slot IN (callee.slot, callee.slot - 1, callee.slot - 2, callee.slot + 1)
UNION{string.Format(CultureInfo.InvariantCulture, Links, "producer")} AND callee.kind = {(int)TelemetrySpanKind.Consumer};";
            using var cmd = CreateCommand(conn, sql, filter);
            if (partition.HasTimeSlots)
            {
                cmd.Parameters.AddWithValue("$producedFrom", FormatUtc(fromUtc.Ticks > MaxQueueTime.Ticks ? fromUtc - MaxQueueTime : fromUtc));
                cmd.Parameters.AddWithValue("$producedTo", FormatUtc(toUtc));
            }
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var link = new ServiceLink { CallerService = reader.GetString(0), CalleeService = reader.GetString(1), Target = reader.GetString(2), CallerKind = (TelemetrySpanKind)reader.GetInt32(3) };
                links[(link.CallerService, link.CalleeService, link.Target)] = link;
            }
        }
        return new(links.Values.ToList());
    }

    public async ValueTask StoreAlertAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default)
    {
        if (_disposed || alert is null) return;
        if (string.IsNullOrEmpty(alert.Id)) alert.Id = Guid.NewGuid().ToString("N");

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var tx = conn.BeginTransaction();
            WriteAlert(conn, alert);
            tx.Commit();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void WriteAlert(SqliteConnection conn, DiagnosticAlert alert)
    {
        using var writer = new SqliteRowWriter(conn, "alert_history", replace: true,
            "id", "rule_id", "rule_name", "severity", "state", "trace_id", "service_name", "environment", "instance_id", "timestamp_utc", "payload_json");
        writer.Text(alert.Id).Text(alert.RuleId).Text(alert.RuleName).Integer((int)alert.Severity).Integer((int)alert.State)
            .Text(alert.TraceId).Text(alert.ServiceName).Text(alert.Environment).Text(alert.InstanceId).Time(alert.TimestampUtc)
            .Blob(Encode(alert, RuntimeLensJsonContext.Default.DiagnosticAlert))
            .WriteRow();
    }

    public async ValueTask<bool> UpdateAlertStateAsync(string alertId, AlertState newState, string? acknowledgedBy = null, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(alertId)) return false;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var tx = conn.BeginTransaction();
            using var select = conn.CreateCommand();
            select.Transaction = tx;
            select.CommandText = "SELECT payload_json FROM alert_history WHERE id = $id;";
            select.Parameters.AddWithValue("$id", alertId.Trim());

            var alert = PayloadCodec.Decode(select.ExecuteScalar(), RuntimeLensJsonContext.Default.DiagnosticAlert);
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

            WriteAlert(conn, alert);
            tx.Commit();
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public ValueTask<IReadOnlyList<DiagnosticAlert>> QueryAlertsAsync(AlertQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        if (_disposed) return new(Array.Empty<DiagnosticAlert>());
        var options = queryOptions ?? new AlertQueryOptions();
        var filter = TelemetryFilters.Alerts(SqliteDialect.Instance, options);

        using var conn = OpenMetaConnection();
        using var cmd = CreateCommand(conn, $"SELECT payload_json FROM alert_history{filter.Sql} ORDER BY timestamp_utc DESC" + SqliteDialect.Instance.Page(TraceQueryEngine.ClampPageSize(options.Limit), 0), filter);
        return new(ReadPayloads(cmd, RuntimeLensJsonContext.Default.DiagnosticAlert, cancellationToken));
    }

    private List<T> ReadNewest<T>(string table, string timeColumn, SqlFilter filter, DateTime? fromUtc, DateTime? toUtc, int limit, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken) where T : class
    {
        var items = new List<T>();
        if (_disposed) return items;
        foreach (var partition in ResolvePartitions(fromUtc, toUtc))
        {
            if (items.Count >= limit) break;
            using var conn = OpenPartition(partition);
            using var cmd = CreateCommand(conn, $"SELECT payload_json FROM {table}{filter.Sql} ORDER BY {timeColumn} DESC" + SqliteDialect.Instance.Page(limit - items.Count, 0), filter);
            items.AddRange(ReadPayloads(cmd, typeInfo, cancellationToken));
        }
        return items;
    }

    private static List<TraceSnapshot> ReadTraces(SqliteConnection conn, string sql, SqlFilter? filter, CancellationToken cancellationToken)
    {
        using var cmd = CreateCommand(conn, sql, filter);
        var spans = ReadPayloads(cmd, RuntimeLensJsonContext.Default.TraceSnapshot, cancellationToken);
        foreach (var span in spans) TelemetryNormalizer.Normalize(span);
        return spans;
    }

    private static List<T> ReadPayloads<T>(SqliteCommand cmd, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken) where T : class
    {
        var items = new List<T>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PayloadCodec.Decode(reader.GetValue(0), typeInfo) is { } item) items.Add(item);
        }
        return items;
    }

    private static int Count(SqliteConnection conn, string table, SqlFilter filter) => Count(conn, table, filter.Sql, filter);

    private static int Count(SqliteConnection conn, string table, string where, SqlFilter filter)
    {
        using var cmd = CreateCommand(conn, $"SELECT COUNT(1) FROM {table}{where};", filter);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static SqliteCommand CreateCommand(SqliteConnection conn, string sql, SqlFilter? filter)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (filter != null)
        {
            foreach (var parameter in filter.Parameters) cmd.Parameters.AddWithValue("$" + parameter.Key, parameter.Value);
        }
        return cmd;
    }
}
