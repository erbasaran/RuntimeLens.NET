#if NET8_0_OR_GREATER
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json.Serialization.Metadata;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using RuntimeLens.Exporters;
using RuntimeLens.Tracing;

namespace RuntimeLens.Storage.Relational;

public abstract partial class RelationalStorageProvider
{
    private const int DeleteBatchSize = 5000;
    private const string NotificationSettingsKey = "default";
    private static readonly TimeSpan MaxPurgeDuration = TimeSpan.FromMinutes(2);

    private static class DocumentKinds
    {
        public const string Dashboard = "dashboard";
        public const string User = "user";
        public const string NotificationSettings = "notification_settings";
    }

    #region Documents

    private async Task<List<T>> ReadDocumentsAsync<T>(DbConnection connection, string kind, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken) where T : class
    {
        var filter = new SqlFilter(Dialect).Compare("kind", "=", kind);
        return await ReadPayloadsAsync(connection, $"SELECT payload_json FROM {TableName(RelationalSchema.Documents)}{filter.Sql}", filter, typeInfo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<T>> ReadDocumentsAsync<T>(string kind, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken) where T : class
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadDocumentsAsync(connection, kind, typeInfo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T?> ReadDocumentAsync<T>(string kind, string key, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken) where T : class
    {
        var filter = new SqlFilter(Dialect).Compare("id", "=", DocumentId(kind, key));
        return (await ReadPayloadsAsync($"SELECT payload_json FROM {TableName(RelationalSchema.Documents)}{filter.Sql}", filter, typeInfo, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    private async Task WriteDocumentAsync<T>(string kind, string key, T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await WriteDocumentAsync(connection, kind, key, value, typeInfo, cancellationToken).ConfigureAwait(false);
    }

    private Task WriteDocumentAsync<T>(DbConnection connection, string kind, string key, T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
        => ReplaceAsync(connection, RelationalSchema.Documents, [Row(RelationalSchema.Documents, DocumentId(kind, key), kind, DateTime.UtcNow, Encode(value, typeInfo))], cancellationToken);

    private async Task<bool> DeleteDocumentAsync(string kind, string key, CancellationToken cancellationToken)
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var filter = new SqlFilter(Dialect).Compare("id", "=", DocumentId(kind, key));
        return await ExecuteAsync(connection, null, $"DELETE FROM {TableName(RelationalSchema.Documents)}{filter.Sql}", filter, cancellationToken).ConfigureAwait(false) > 0;
    }

    private static string DocumentId(string kind, string key) => $"{kind}:{key.Trim()}";

    #endregion

    public async ValueTask<IReadOnlyList<DashboardDefinition>> GetDashboardsAsync(CancellationToken cancellationToken = default)
        => (await ReadDocumentsAsync(DocumentKinds.Dashboard, RuntimeLensJsonContext.Default.DashboardDefinition, cancellationToken).ConfigureAwait(false))
            .OrderBy(static d => d.SortOrder).ThenBy(static d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public async ValueTask<DashboardDefinition?> GetDashboardByIdAsync(string dashboardId, CancellationToken cancellationToken = default)
        => string.IsNullOrWhiteSpace(dashboardId) ? null : await ReadDocumentAsync(DocumentKinds.Dashboard, dashboardId, RuntimeLensJsonContext.Default.DashboardDefinition, cancellationToken).ConfigureAwait(false);

    public async ValueTask SaveDashboardAsync(DashboardDefinition dashboard, CancellationToken cancellationToken = default)
    {
        if (dashboard is null) return;
        if (string.IsNullOrWhiteSpace(dashboard.Id)) dashboard.Id = Guid.NewGuid().ToString("N");
        dashboard.UpdatedAtUtc = DateTime.UtcNow;
        if (dashboard.CreatedAtUtc == default) dashboard.CreatedAtUtc = dashboard.UpdatedAtUtc;
        await WriteDocumentAsync(DocumentKinds.Dashboard, dashboard.Id, dashboard, RuntimeLensJsonContext.Default.DashboardDefinition, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> DeleteDashboardAsync(string dashboardId, CancellationToken cancellationToken = default)
        => !string.IsNullOrWhiteSpace(dashboardId) && await DeleteDocumentAsync(DocumentKinds.Dashboard, dashboardId, cancellationToken).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<DashboardUser>> GetUsersAsync(CancellationToken cancellationToken = default)
        => (await ReadDocumentsAsync(DocumentKinds.User, RuntimeLensJsonContext.Default.DashboardUser, cancellationToken).ConfigureAwait(false))
            .OrderByDescending(static u => u.IsRoot).ThenBy(static u => u.CreatedAtUtc).ToList();

    public async ValueTask<DashboardUser?> GetUserByIdAsync(string userId, CancellationToken cancellationToken = default)
        => string.IsNullOrWhiteSpace(userId) ? null : await ReadDocumentAsync(DocumentKinds.User, userId, RuntimeLensJsonContext.Default.DashboardUser, cancellationToken).ConfigureAwait(false);

    public async ValueTask<DashboardUser?> GetUserByUsernameAsync(string username, CancellationToken cancellationToken = default)
        => string.IsNullOrWhiteSpace(username) ? null : (await GetUsersAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(u => u.Username.Equals(username.Trim(), StringComparison.OrdinalIgnoreCase));

    public async ValueTask SaveUserAsync(DashboardUser user, CancellationToken cancellationToken = default)
    {
        if (user is null || string.IsNullOrWhiteSpace(user.Username)) return;
        if (string.IsNullOrWhiteSpace(user.Id)) user.Id = Guid.NewGuid().ToString("N");
        user.UpdatedAtUtc = DateTime.UtcNow;
        if (user.CreatedAtUtc == default) user.CreatedAtUtc = user.UpdatedAtUtc;
        user.Username = user.Username.Trim();
        user.AllServicesAccess = user.IsRoot || user.AllServicesAccess;
        user.AllowedServices = user.AllServicesAccess
            ? []
            : (user.AllowedServices ?? []).Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        await WriteDocumentAsync(DocumentKinds.User, user.Id, user, RuntimeLensJsonContext.Default.DashboardUser, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> DeleteUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        // The root user can never be deleted at the storage layer either.
        var user = await GetUserByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        return user is { IsRoot: false } && await DeleteDocumentAsync(DocumentKinds.User, userId, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AlertNotificationSettings?> GetNotificationSettingsAsync(CancellationToken cancellationToken = default)
        => await ReadDocumentAsync(DocumentKinds.NotificationSettings, NotificationSettingsKey, RuntimeLensJsonContext.Default.AlertNotificationSettings, cancellationToken).ConfigureAwait(false);

    public async ValueTask SaveNotificationSettingsAsync(AlertNotificationSettings settings, CancellationToken cancellationToken = default)
    {
        if (settings is null) return;
        settings.UpdatedAtUtc = DateTime.UtcNow;
        await WriteDocumentAsync(DocumentKinds.NotificationSettings, NotificationSettingsKey, settings, RuntimeLensJsonContext.Default.AlertNotificationSettings, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask StoreAuditEntryAsync(DashboardAuditEntry entry, CancellationToken cancellationToken = default)
    {
        if (entry is null) return;
        if (string.IsNullOrWhiteSpace(entry.Id)) entry.Id = Guid.NewGuid().ToString("N");
        if (entry.TimestampUtc == default) entry.TimestampUtc = DateTime.UtcNow;
        await WriteAsync(RelationalSchema.Audit, [entry], ToRow, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<PagedQueryResult<DashboardAuditEntry>> QueryAuditEntriesAsync(AuditQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        var options = queryOptions ?? new AuditQueryOptions();
        var page = Math.Max(1, options.Page);
        var pageSize = Math.Clamp(options.PageSize, 5, 200);
        var filter = TelemetryFilters.Audit(Dialect, options);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var total = await CountAsync(connection, RelationalSchema.Audit, filter, cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, $"SELECT id, timestamp_utc, username, role, action, target, details, ip_address, success FROM {TableName(RelationalSchema.Audit)}{filter.Sql} ORDER BY timestamp_utc DESC, id" + Dialect.Page(pageSize, (int)Math.Min(int.MaxValue - pageSize, (page - 1L) * pageSize)), filter);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var items = new List<DashboardAuditEntry>(pageSize);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(new DashboardAuditEntry
            {
                Id = reader.GetString(0),
                TimestampUtc = ReadTimestamp(reader, 1),
                Username = ReadText(reader, 2),
                Role = ReadText(reader, 3),
                Action = ReadText(reader, 4),
                Target = ReadText(reader, 5),
                Details = ReadText(reader, 6),
                IpAddress = ReadText(reader, 7),
                Success = ReadInt(reader, 8) != 0
            });
        }
        return new PagedQueryResult<DashboardAuditEntry> { Items = items, TotalCount = Math.Min(total, MaxCountedRows), IsTotalCapped = total > MaxCountedRows, Page = page, PageSize = pageSize };
    }

    #region Retention and statistics

    /// <summary>
    /// Deletes expired rows in small batches. The disk budget of the policy applies to embedded stores only, because deleting
    /// rows does not shrink the files of a database server.
    /// </summary>
    async ValueTask<bool> ILeaseStore.TryAcquireLeaseAsync(string name, string owner, TimeSpan duration, CancellationToken cancellationToken)
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        var now = DateTime.UtcNow;
        var row = Row(RelationalSchema.Leases, name, owner, now + duration);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var filter = new SqlFilter(Dialect);
        var assignments = $"owner = {filter.Bind(owner)}, expires_utc = {filter.Bind(row[2]!)}";
        filter.Add($"name = {filter.Bind(row[0]!)}");
        filter.Add($"(owner = {filter.Bind(owner)} OR expires_utc < {filter.Bind(Dialect.Timestamp(now))})");
        if (await ExecuteAsync(connection, null, $"UPDATE {TableName(RelationalSchema.Leases)} SET {assignments}{filter.Sql}", filter, cancellationToken).ConfigureAwait(false) > 0) return true;

        // The first process creates the row. If another one is faster, its row is kept and this insert is skipped.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var inserted = await InsertAsync(connection, transaction, RelationalSchema.Leases, [row], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return inserted;
    }

    public async ValueTask PurgeExpiredAsync(RetentionPolicy policy, CancellationToken cancellationToken = default)
    {
        if (policy is null) return;
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var watch = Stopwatch.StartNew();

        if (policy.EnforceTimeRetention)
        {
            await DeleteOlderAsync(RelationalSchema.Traces, RetentionWindow.GetCutoff(now, policy.Traces)).ConfigureAwait(false);
            await DeleteOlderAsync(RelationalSchema.Logs, RetentionWindow.GetCutoff(now, policy.Logs)).ConfigureAwait(false);
            await DeleteOlderAsync(RelationalSchema.Metrics, RetentionWindow.GetCutoff(now, policy.Metrics)).ConfigureAwait(false);
            await DeleteOlderAsync(RelationalSchema.RuntimeSnapshots, RetentionWindow.GetCutoff(now, policy.RuntimeSnapshots)).ConfigureAwait(false);
            await DeleteOlderAsync(RelationalSchema.Alerts, RetentionWindow.GetCutoff(now, policy.Alerts)).ConfigureAwait(false);

            var longest = new[] { policy.Traces, policy.Logs, policy.Metrics, policy.RuntimeSnapshots }.Max();
            for (var i = 0; i < SpanRollupAggregator.DefaultResolutions.Length; i++)
            {
                var retention = SpanRollupAggregator.DefaultRetention[i] == TimeSpan.MaxValue ? longest : SpanRollupAggregator.DefaultRetention[i];
                await DeleteOlderAsync(RelationalSchema.Rollups, RetentionWindow.GetCutoff(now, retention), SpanRollupAggregator.DefaultResolutions[i]).ConfigureAwait(false);
            }
        }

        if (policy.EnforceRowCaps)
        {
            await TrimAsync(RelationalSchema.Traces, Math.Max(100, policy.MaxTraces)).ConfigureAwait(false);
            await TrimAsync(RelationalSchema.Logs, Math.Max(100, policy.MaxLogs)).ConfigureAwait(false);
            await TrimAsync(RelationalSchema.Metrics, Math.Max(100, policy.MaxMetrics)).ConfigureAwait(false);
            await TrimAsync(RelationalSchema.RuntimeSnapshots, Math.Max(60, policy.MaxRuntimeSnapshots)).ConfigureAwait(false);
            await TrimAsync(RelationalSchema.Alerts, Math.Max(50, policy.MaxAlerts)).ConfigureAwait(false);
        }

        async Task DeleteOlderAsync(SqlTable table, DateTime cutoffUtc, int? resolution = null)
        {
            var filter = new SqlFilter(Dialect);
            if (resolution.HasValue) filter.Compare("resolution_seconds", "=", resolution.Value);
            filter.Compare(table.TimeColumn!, "<", Dialect.Timestamp(cutoffUtc));
            var sql = Dialect.DeleteBatch(TableName(table), filter.Sql.Substring(" WHERE ".Length), DeleteBatchSize);

            // The remaining rows are removed by the next sweep when a large backlog exceeds the time budget.
            while (watch.Elapsed < MaxPurgeDuration && await ExecuteAsync(connection, null, sql, filter, cancellationToken).ConfigureAwait(false) >= DeleteBatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        async Task TrimAsync(SqlTable table, int maximum)
        {
            await using var command = CreateCommand(connection, $"SELECT {table.TimeColumn} FROM {TableName(table)} ORDER BY {table.TimeColumn} DESC" + Dialect.Page(1, maximum));
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is DateTime cutoff) await DeleteOlderAsync(table, SqlDialect.ToUtc(cutoff)).ConfigureAwait(false);
        }
    }

    public async ValueTask<StorageStats> GetStorageStatsAsync(CancellationToken cancellationToken = default)
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var sizes = await ReadTableSizesAsync(connection, cancellationToken).ConfigureAwait(false);
        return new StorageStats
        {
            ProviderName = ProviderName,
            TraceCount = Rows(RelationalSchema.Traces),
            LogCount = Rows(RelationalSchema.Logs),
            MetricCount = Rows(RelationalSchema.Metrics),
            RuntimeSnapshotCount = Rows(RelationalSchema.RuntimeSnapshots),
            AlertCount = Rows(RelationalSchema.Alerts),
            DashboardCount = (await ReadDocumentsAsync(connection, DocumentKinds.Dashboard, RuntimeLensJsonContext.Default.DashboardDefinition, cancellationToken).ConfigureAwait(false)).Count,
            EstimatedSizeBytes = sizes.Values.Sum(static s => s.Bytes)
        };

        long Rows(SqlTable table) => sizes.TryGetValue(UnqualifiedName(table.Name), out var size) ? Math.Max(0, size.Rows) : 0;
    }

    /// <summary>Deletes all telemetry. Dashboards, users, settings, and the audit log are kept.</summary>
    public async ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
        _rollups.Clear();
        _metricNames.Clear();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        foreach (var table in new[] { RelationalSchema.Traces, RelationalSchema.Logs, RelationalSchema.Metrics, RelationalSchema.RuntimeSnapshots, RelationalSchema.Alerts, RelationalSchema.Rollups })
        {
            await ExecuteAsync(connection, null, $"TRUNCATE TABLE {TableName(table)}", null, cancellationToken).ConfigureAwait(false);
        }
    }

    #endregion
}
#endif
