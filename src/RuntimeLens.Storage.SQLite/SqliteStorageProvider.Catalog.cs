using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Exporters;
using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.SQLite;

public sealed partial class SqliteStorageProvider
{
    public async ValueTask<IReadOnlyList<DashboardDefinition>> GetDashboardsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<DashboardDefinition>();

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT definition_json FROM dashboards ORDER BY sort_order ASC, name COLLATE NOCASE ASC;";

        var list = new List<DashboardDefinition>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var dash = JsonSerializer.Deserialize(reader.GetString(0), RuntimeLensJsonContext.Default.DashboardDefinition);
            if (dash != null) list.Add(dash);
        }
        return list;
    }

    public async ValueTask<DashboardDefinition?> GetDashboardByIdAsync(string dashboardId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(dashboardId)) return null;

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT definition_json FROM dashboards WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", dashboardId.Trim());

        var json = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return json != null ? JsonSerializer.Deserialize(json, RuntimeLensJsonContext.Default.DashboardDefinition) : null;
    }

    public async ValueTask SaveDashboardAsync(DashboardDefinition dashboard, CancellationToken cancellationToken = default)
    {
        if (_disposed || dashboard is null) return;

        if (string.IsNullOrWhiteSpace(dashboard.Id)) dashboard.Id = Guid.NewGuid().ToString("N");
        dashboard.UpdatedAtUtc = DateTime.UtcNow;
        if (dashboard.CreatedAtUtc == default) dashboard.CreatedAtUtc = dashboard.UpdatedAtUtc;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var tx = conn.BeginTransaction();
            UpsertDashboardInternal(conn, tx, dashboard);
            tx.Commit();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<bool> DeleteDashboardAsync(string dashboardId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(dashboardId)) return false;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM dashboards WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", dashboardId.Trim());
            return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<IReadOnlyList<DashboardUser>> GetUsersAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<DashboardUser>();

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT id, username, display_name, password_hash, password_salt, role, is_root, is_active, created_at_utc, updated_at_utc, last_login_at_utc, all_services_access, allowed_services_json
FROM users
ORDER BY is_root DESC, created_at_utc ASC;";

        var list = new List<DashboardUser>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadUserRow(reader));
        }
        return list;
    }

    public async ValueTask<DashboardUser?> GetUserByIdAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(userId)) return null;

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT id, username, display_name, password_hash, password_salt, role, is_root, is_active, created_at_utc, updated_at_utc, last_login_at_utc, all_services_access, allowed_services_json
FROM users WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", userId.Trim());

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadUserRow(reader) : null;
    }

    public async ValueTask<DashboardUser?> GetUserByUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(username)) return null;

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT id, username, display_name, password_hash, password_salt, role, is_root, is_active, created_at_utc, updated_at_utc, last_login_at_utc, all_services_access, allowed_services_json
FROM users WHERE username = $u COLLATE NOCASE LIMIT 1;";
        cmd.Parameters.AddWithValue("$u", username.Trim());

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadUserRow(reader) : null;
    }

    public async ValueTask SaveUserAsync(DashboardUser user, CancellationToken cancellationToken = default)
    {
        if (_disposed || user is null || string.IsNullOrWhiteSpace(user.Username)) return;

        if (string.IsNullOrWhiteSpace(user.Id)) user.Id = Guid.NewGuid().ToString("N");
        var now = DateTime.UtcNow;
        if (user.CreatedAtUtc == default) user.CreatedAtUtc = now;
        user.UpdatedAtUtc = now;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var cmd = conn.CreateCommand();
            var effectiveAllServices = user.IsRoot || user.AllServicesAccess;
            var normalizedServices = effectiveAllServices
                ? new List<string>()
                : (user.AllowedServices ?? new List<string>())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .ToList();

            cmd.CommandText = @"
INSERT OR REPLACE INTO users (
    id, username, display_name, password_hash, password_salt, role, is_root, is_active, all_services_access, allowed_services_json, created_at_utc, updated_at_utc, last_login_at_utc
) VALUES (
    $id, $u, $dn, $ph, $ps, $role, $root, $active, $allSvc, $allowedSvc, $created, $updated, $lastLogin
);";
            cmd.Parameters.AddWithValue("$id", user.Id);
            cmd.Parameters.AddWithValue("$u", user.Username.Trim());
            cmd.Parameters.AddWithValue("$dn", user.DisplayName ?? string.Empty);
            cmd.Parameters.AddWithValue("$ph", user.PasswordHash ?? string.Empty);
            cmd.Parameters.AddWithValue("$ps", user.PasswordSalt ?? string.Empty);
            cmd.Parameters.AddWithValue("$role", (int)user.Role);
            cmd.Parameters.AddWithValue("$root", user.IsRoot ? 1 : 0);
            cmd.Parameters.AddWithValue("$active", user.IsActive ? 1 : 0);
            cmd.Parameters.AddWithValue("$allSvc", effectiveAllServices ? 1 : 0);
            cmd.Parameters.AddWithValue("$allowedSvc", JsonSerializer.Serialize(normalizedServices, RuntimeLensJsonContext.Default.ListString));
            cmd.Parameters.AddWithValue("$created", FormatUtc(user.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$updated", FormatUtc(user.UpdatedAtUtc));
            cmd.Parameters.AddWithValue("$lastLogin", user.LastLoginAtUtc.HasValue ? (object)FormatUtc(user.LastLoginAtUtc.Value) : DBNull.Value);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<bool> DeleteUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(userId)) return false;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var cmd = conn.CreateCommand();
            // Root user can never be deleted at the storage layer either
            cmd.CommandText = "DELETE FROM users WHERE id = $id AND is_root = 0;";
            cmd.Parameters.AddWithValue("$id", userId.Trim());
            return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask StoreAuditEntryAsync(DashboardAuditEntry entry, CancellationToken cancellationToken = default)
    {
        if (_disposed || entry is null) return;
        if (string.IsNullOrWhiteSpace(entry.Id)) entry.Id = Guid.NewGuid().ToString("N");
        if (entry.TimestampUtc == default) entry.TimestampUtc = DateTime.UtcNow;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT OR REPLACE INTO audit_logs (id, timestamp_utc, username, role, action, target, details, ip_address, success)
VALUES ($id, $ts, $u, $role, $act, $tgt, $det, $ip, $ok);";
            cmd.Parameters.AddWithValue("$id", entry.Id);
            cmd.Parameters.AddWithValue("$ts", FormatUtc(entry.TimestampUtc));
            cmd.Parameters.AddWithValue("$u", entry.Username ?? string.Empty);
            cmd.Parameters.AddWithValue("$role", entry.Role ?? string.Empty);
            cmd.Parameters.AddWithValue("$act", entry.Action ?? string.Empty);
            cmd.Parameters.AddWithValue("$tgt", entry.Target ?? string.Empty);
            cmd.Parameters.AddWithValue("$det", entry.Details ?? string.Empty);
            cmd.Parameters.AddWithValue("$ip", entry.IpAddress ?? string.Empty);
            cmd.Parameters.AddWithValue("$ok", entry.Success ? 1 : 0);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<PagedQueryResult<DashboardAuditEntry>> QueryAuditEntriesAsync(AuditQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        if (_disposed) return new PagedQueryResult<DashboardAuditEntry>();
        queryOptions ??= new AuditQueryOptions();

        var page = Math.Max(1, queryOptions.Page);
        var pageSize = Math.Max(5, Math.Min(200, queryOptions.PageSize));
        var offset = (page - 1) * pageSize;

        var filter = TelemetryFilters.Audit(SqliteDialect.Instance, queryOptions);
        using var conn = OpenMetaConnection();
        var total = Count(conn, "audit_logs", filter);
        using var dataCmd = CreateCommand(conn, $"SELECT id, timestamp_utc, username, role, action, target, details, ip_address, success FROM audit_logs{filter.Sql} ORDER BY timestamp_utc DESC" + SqliteDialect.Instance.Page(pageSize, offset), filter);

        var items = new List<DashboardAuditEntry>(pageSize);
        using var reader = await dataCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            DateTime.TryParse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ts);
            items.Add(new DashboardAuditEntry
            {
                Id = reader.GetString(0),
                TimestampUtc = ts,
                Username = reader.GetString(2),
                Role = reader.GetString(3),
                Action = reader.GetString(4),
                Target = reader.GetString(5),
                Details = reader.GetString(6),
                IpAddress = reader.GetString(7),
                Success = reader.GetInt32(8) != 0
            });
        }

        return new PagedQueryResult<DashboardAuditEntry>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        };
    }

    private static DashboardUser ReadUserRow(SqliteDataReader reader)
    {
        DateTime.TryParse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var created);
        DateTime.TryParse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var updated);
        DateTime? lastLogin = null;
        if (!reader.IsDBNull(10) && DateTime.TryParse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ll))
        {
            lastLogin = ll;
        }

        var isRoot = reader.GetInt32(6) != 0;
        var allServicesAccess = isRoot || reader.IsDBNull(11) || reader.GetInt32(11) != 0;
        var allowedServices = new List<string>();
        if (!allServicesAccess && !reader.IsDBNull(12))
        {
            var rawJson = reader.GetString(12);
            if (!string.IsNullOrWhiteSpace(rawJson))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize(rawJson, RuntimeLensJsonContext.Default.ListString);
                    if (parsed != null) allowedServices = parsed;
                }
                catch
                {
                }
            }
        }

        return new DashboardUser
        {
            Id = reader.GetString(0),
            Username = reader.GetString(1),
            DisplayName = reader.GetString(2),
            PasswordHash = reader.GetString(3),
            PasswordSalt = reader.GetString(4),
            Role = (DashboardUserRole)reader.GetInt32(5),
            IsRoot = isRoot,
            IsActive = reader.GetInt32(7) != 0,
            AllServicesAccess = allServicesAccess,
            AllowedServices = allowedServices,
            CreatedAtUtc = created,
            UpdatedAtUtc = updated,
            LastLoginAtUtc = lastLogin
        };
    }

    private static void UpsertDashboardInternal(SqliteConnection conn, SqliteTransaction tx, DashboardDefinition dashboard)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
INSERT OR REPLACE INTO dashboards (id, name, description, schema_version, sort_order, is_default, created_at_utc, updated_at_utc, definition_json)
VALUES ($id, $name, $desc, $ver, $ord, $def, $created, $updated, $json);";
        cmd.Parameters.AddWithValue("$id", dashboard.Id);
        cmd.Parameters.AddWithValue("$name", dashboard.Name ?? string.Empty);
        cmd.Parameters.AddWithValue("$desc", dashboard.Description ?? string.Empty);
        cmd.Parameters.AddWithValue("$ver", dashboard.SchemaVersion);
        cmd.Parameters.AddWithValue("$ord", dashboard.SortOrder);
        cmd.Parameters.AddWithValue("$def", dashboard.IsDefault ? 1 : 0);
        cmd.Parameters.AddWithValue("$created", FormatUtc(dashboard.CreatedAtUtc == default ? DateTime.UtcNow : dashboard.CreatedAtUtc));
        cmd.Parameters.AddWithValue("$updated", FormatUtc(dashboard.UpdatedAtUtc == default ? DateTime.UtcNow : dashboard.UpdatedAtUtc));
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(dashboard, RuntimeLensJsonContext.Default.DashboardDefinition));
        cmd.ExecuteNonQuery();
    }

    public ValueTask<AlertNotificationSettings?> GetNotificationSettingsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return new ValueTask<AlertNotificationSettings?>((AlertNotificationSettings?)null);

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json FROM notification_settings WHERE id = 'default' LIMIT 1;";
        var raw = cmd.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ValueTask<AlertNotificationSettings?>((AlertNotificationSettings?)null);
        }

        try
        {
            var settings = JsonSerializer.Deserialize(raw!, RuntimeLensJsonContext.Default.AlertNotificationSettings);
            return new ValueTask<AlertNotificationSettings?>(settings);
        }
        catch
        {
            return new ValueTask<AlertNotificationSettings?>((AlertNotificationSettings?)null);
        }
    }

    public async ValueTask SaveNotificationSettingsAsync(AlertNotificationSettings settings, CancellationToken cancellationToken = default)
    {
        if (_disposed || settings is null) return;
        settings.UpdatedAtUtc = DateTime.UtcNow;

        var json = JsonSerializer.Serialize(settings, RuntimeLensJsonContext.Default.AlertNotificationSettings);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO notification_settings (id, updated_at_utc, payload_json)
VALUES ('default', $updated, $payload)
ON CONFLICT(id) DO UPDATE SET
    updated_at_utc = excluded.updated_at_utc,
    payload_json = excluded.payload_json;";
            cmd.Parameters.AddWithValue("$updated", FormatUtc(settings.UpdatedAtUtc));
            cmd.Parameters.AddWithValue("$payload", json);
            cmd.ExecuteNonQuery();
            EnsureUserServiceColumns(conn);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
