using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using RuntimeLens.Exporters;
using RuntimeLens.Options;
using RuntimeLens.Utils;

namespace RuntimeLens.Storage;

/// <summary>
/// Append-only, NativeAOT-safe JSON Lines (JSONL) persistent storage provider with batched writes,
/// automatic file size rotation, archive pruning, atomic dashboard/user persistence, and audit trail support.
/// </summary>
public class JsonLinesStorageProvider : IRuntimeLensStore, IRuntimeLensUserStore, INotificationConfigStore, ISpanRollupStore, IServiceLinkStore, IMetricNameStore, IDisposable
{
    private readonly InMemoryStorageProvider _memory;
    private readonly string _traceFilePath;
    private readonly string _logFilePath;
    private readonly string _dashboardsFilePath;
    private readonly string _usersFilePath;
    private readonly string _auditFilePath;
    private readonly string _notificationsFilePath;
    private readonly long _maxFileSizeBytes;
    private readonly int _maxArchivedFiles;
    private readonly bool _enableRotation;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly ConcurrentDictionary<string, DashboardUser> _users = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<DashboardAuditEntry> _auditEntries = new();
    private bool _disposed;

    private const int LoadChunkSize = 1000;

    /// <summary>Lines kept per file while the disk cannot be written. After that, the oldest are given up.</summary>
    private const int MaxPendingChars = 8 * 1024 * 1024;

    private readonly Dictionary<string, StringBuilder> _pendingLines = new(StringComparer.Ordinal);
    private IReadOnlyList<LogRecord>? _failedLogs;

    public string ProviderName => "JsonLines";

    public JsonLinesStorageProvider(StorageOptions options, RetentionOptions? retention = null)
    {
        options ??= new StorageOptions();
        _memory = new InMemoryStorageProvider(options, retention);

        _traceFilePath = !string.IsNullOrWhiteSpace(options.FilePath) ? options.FilePath : "runtimelens-traces.json";
        _logFilePath = DeriveSidecarPath(_traceFilePath, ".logs.jsonl");
        _dashboardsFilePath = DeriveSidecarPath(_traceFilePath, ".dashboards.json");
        _usersFilePath = DeriveSidecarPath(_traceFilePath, ".users.json");
        _auditFilePath = DeriveSidecarPath(_traceFilePath, ".audit.jsonl");
        _notificationsFilePath = DeriveSidecarPath(_traceFilePath, ".notifications.json");
        _maxFileSizeBytes = options.MaxFileSizeBytes > 0 ? options.MaxFileSizeBytes : 25L * 1024 * 1024;
        _maxArchivedFiles = Math.Max(0, options.MaxArchivedFiles);
        _enableRotation = options.EnableRotation;

        LoadFromDisk();
    }

    private static string DeriveSidecarPath(string basePath, string suffix)
    {
        var dir = Path.GetDirectoryName(basePath);
        var nameWithoutExt = Path.GetFileNameWithoutExtension(basePath);
        var fileName = nameWithoutExt + suffix;
        return string.IsNullOrEmpty(dir) ? fileName : Path.Combine(dir, fileName);
    }

    private void LoadFromDisk()
    {
        try
        {
            if (File.Exists(_traceFilePath))
            {
                // Load in chunks: the ring buffer keeps only the newest spans, so large files must not be held in memory at once.
                var loadedTraces = new List<TraceSnapshot>(LoadChunkSize);
                foreach (var line in File.ReadLines(_traceFilePath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var snapshot = JsonSerializer.Deserialize(line, RuntimeLensJsonContext.Default.TraceSnapshot);
                        if (snapshot != null) loadedTraces.Add(snapshot);
                    }
                    catch
                    {
                        // Ignore corrupted individual lines during startup load
                    }

                    if (loadedTraces.Count >= LoadChunkSize)
                    {
                        _memory.StoreTracesBatchAsync(loadedTraces).AsTask().GetAwaiter().GetResult();
                        loadedTraces.Clear();
                    }
                }

                if (loadedTraces.Count > 0)
                {
                    _memory.StoreTracesBatchAsync(loadedTraces).AsTask().GetAwaiter().GetResult();
                }
            }

            if (File.Exists(_logFilePath))
            {
                var loadedLogs = new List<LogRecord>(LoadChunkSize);
                foreach (var line in File.ReadLines(_logFilePath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var record = JsonSerializer.Deserialize(line, RuntimeLensJsonContext.Default.LogRecord);
                        if (record != null) loadedLogs.Add(record);
                    }
                    catch
                    {
                        // Ignore corrupted lines
                    }

                    if (loadedLogs.Count >= LoadChunkSize)
                    {
                        _memory.StoreLogsBatchAsync(loadedLogs).AsTask().GetAwaiter().GetResult();
                        loadedLogs.Clear();
                    }
                }

                if (loadedLogs.Count > 0)
                {
                    _memory.StoreLogsBatchAsync(loadedLogs).AsTask().GetAwaiter().GetResult();
                }
            }

            if (File.Exists(_dashboardsFilePath))
            {
                var json = File.ReadAllText(_dashboardsFilePath);
                var loadedDashboards = JsonSerializer.Deserialize(json, RuntimeLensJsonContext.Default.ListDashboardDefinition);
                if (loadedDashboards != null)
                {
                    foreach (var d in loadedDashboards)
                    {
                        _memory.SaveDashboardAsync(d).AsTask().GetAwaiter().GetResult();
                    }
                }
            }

            if (File.Exists(_usersFilePath))
            {
                var usersJson = File.ReadAllText(_usersFilePath);
                var loadedUsers = JsonSerializer.Deserialize(usersJson, RuntimeLensJsonContext.Default.ListDashboardUser);
                if (loadedUsers != null)
                {
                    foreach (var u in loadedUsers)
                    {
                        if (u != null && !string.IsNullOrWhiteSpace(u.Id))
                            _users[u.Id] = u;
                    }
                }
            }

            if (File.Exists(_auditFilePath))
            {
                foreach (var line in File.ReadLines(_auditFilePath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var entry = JsonSerializer.Deserialize(line, RuntimeLensJsonContext.Default.DashboardAuditEntry);
                        if (entry != null)
                        {
                            _auditEntries.Enqueue(entry);
                            while (_auditEntries.Count > 20_000) _auditEntries.TryDequeue(out _);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            if (File.Exists(_notificationsFilePath))
            {
                var json = File.ReadAllText(_notificationsFilePath, Encoding.UTF8);
                var loadedNotif = JsonSerializer.Deserialize(json, RuntimeLensJsonContext.Default.AlertNotificationSettings);
                if (loadedNotif != null)
                {
                    _memory.SaveNotificationSettingsAsync(loadedNotif).AsTask().GetAwaiter().GetResult();
                }
            }
        }
        catch
        {
            // Never crash host app on unreadable persistence file
        }
    }

    public ValueTask StoreAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        return snapshot is null ? default : StoreTracesBatchAsync(new[] { snapshot }, cancellationToken);
    }

    public async ValueTask StoreTracesBatchAsync(IReadOnlyList<TraceSnapshot> snapshots, CancellationToken cancellationToken = default)
    {
        if (snapshots is null || snapshots.Count == 0) return;

        var valid = new List<TraceSnapshot>(snapshots.Count);
        for (var i = 0; i < snapshots.Count; i++)
        {
            var s = snapshots[i];
            if (_memory.Add(s))
            {
                valid.Add(s);
            }
        }

        // Spans of a repeated batch are known already. Their lines may still be waiting for the disk, though.
        var sb = new StringBuilder(valid.Count * 512);
        for (var i = 0; i < valid.Count; i++)
        {
            sb.AppendLine(JsonSerializer.Serialize(valid[i], RuntimeLensJsonContext.Default.TraceSnapshot));
        }

        await AppendWithRotationAsync(_traceFilePath, sb.ToString(), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask StoreLogsBatchAsync(IReadOnlyList<LogRecord> logs, CancellationToken cancellationToken = default)
    {
        if (logs is null || logs.Count == 0) return;

        var sb = new StringBuilder();

        // The pipeline repeats a batch that could not be written. It is in memory and in the pending lines already.
        if (!ReferenceEquals(logs, _failedLogs))
        {
            await _memory.StoreLogsBatchAsync(logs, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < logs.Count; i++)
            {
                if (logs[i] is null) continue;
                sb.AppendLine(JsonSerializer.Serialize(logs[i], RuntimeLensJsonContext.Default.LogRecord));
            }
        }

        try
        {
            await AppendWithRotationAsync(_logFilePath, sb.ToString(), cancellationToken).ConfigureAwait(false);
            _failedLogs = null;
        }
        catch
        {
            _failedLogs = logs;
            throw;
        }
    }

    /// <summary>
    /// Appends lines to a file. When the disk is full or the file is locked, the lines are kept for the next attempt and the error is
    /// reported to the caller, so that it shows up in the statistics and in the log of the application.
    /// </summary>
    private async Task AppendWithRotationAsync(string filePath, string content, CancellationToken cancellationToken)
    {
        if (_disposed) return;

        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_pendingLines.TryGetValue(filePath, out var pending)) content = pending.Append(content).ToString();
            if (content.Length == 0) return;

            try
            {
                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (_enableRotation && File.Exists(filePath) && new FileInfo(filePath).Length >= _maxFileSizeBytes)
                {
                    RotateFileLocked(filePath);
                }

                await AppendAllAsync(filePath, Encoding.UTF8.GetBytes(content)).ConfigureAwait(false);
                _pendingLines.Remove(filePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                KeepPending(filePath, content);
                throw;
            }
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private static async Task AppendAllAsync(string filePath, byte[] bytes)
    {
        using var stream = new FileStream(filePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 4096, useAsync: true);
        var start = stream.Seek(0, SeekOrigin.End);
        try
        {
            await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Remove what was written, otherwise the next attempt would continue in the middle of a line.
            stream.SetLength(start);
            throw;
        }
    }

    private void KeepPending(string filePath, string content)
    {
        if (content.Length > MaxPendingChars)
        {
            var firstLine = content.IndexOf('\n', content.Length - MaxPendingChars) + 1;
            content = firstLine > 0 ? content.Substring(firstLine) : string.Empty;
        }
        _pendingLines[filePath] = new StringBuilder(content);
    }

    private void RotateFileLocked(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(dir)) dir = ".";
        var baseName = Path.GetFileNameWithoutExtension(filePath);
        var ext = Path.GetExtension(filePath);
        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var archivePath = Path.Combine(dir, $"{baseName}.{timestamp}{ext}");

        try
        {
            File.Move(filePath, archivePath);
        }
        catch
        {
            return;
        }

        // Prune archives beyond MaxArchivedFiles
        try
        {
            var pattern = $"{baseName}.*{ext}";
            var archives = Directory.GetFiles(dir, pattern)
                .Where(f => !string.Equals(Path.GetFullPath(f), Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .Skip(_maxArchivedFiles)
                .ToList();

            foreach (var oldArchive in archives)
            {
                try { File.Delete(oldArchive); } catch { }
            }
        }
        catch
        {
            // Ignore cleanup failure
        }
    }

    public ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesAsync(int limit = 100, int offset = 0, CancellationToken cancellationToken = default)
        => _memory.GetTracesAsync(limit, offset, cancellationToken);

    public ValueTask<PagedQueryResult<TraceSnapshot>> QueryTracesAsync(TraceQueryOptions queryOptions, CancellationToken cancellationToken = default)
        => _memory.QueryTracesAsync(queryOptions, cancellationToken);

    public ValueTask<TraceSnapshot?> GetTraceByIdAsync(string traceId, CancellationToken cancellationToken = default)
        => _memory.GetTraceByIdAsync(traceId, cancellationToken);

    public ValueTask<IReadOnlyList<TraceSnapshot>> GetTraceSpansAsync(string traceId, CancellationToken cancellationToken = default)
        => _memory.GetTraceSpansAsync(traceId, cancellationToken);

    public ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesInRangeAsync(DateTime? fromUtc, DateTime? toUtc, string? serviceName = null, string? environment = null, string? instanceId = null, int limit = 5000, CancellationToken cancellationToken = default)
        => _memory.GetTracesInRangeAsync(fromUtc, toUtc, serviceName, environment, instanceId, limit, cancellationToken);

    public ValueTask<IReadOnlyList<SpanRollup>> QuerySpanRollupsAsync(SpanRollupQuery query, CancellationToken cancellationToken = default)
        => _memory.QuerySpanRollupsAsync(query, cancellationToken);

    public ValueTask<IReadOnlyList<ServiceLink>> GetServiceLinksAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
        => _memory.GetServiceLinksAsync(fromUtc, toUtc, cancellationToken);

    public ValueTask<IReadOnlyList<TraceSnapshot>> SearchTracesAsync(string query, CancellationToken cancellationToken = default)
        => _memory.SearchTracesAsync(query, cancellationToken);

    public ValueTask<PagedQueryResult<LogRecord>> QueryLogsAsync(LogQueryOptions queryOptions, CancellationToken cancellationToken = default)
        => _memory.QueryLogsAsync(queryOptions, cancellationToken);

    public ValueTask StoreMetricsBatchAsync(IReadOnlyList<MetricPoint> metrics, CancellationToken cancellationToken = default)
        => _memory.StoreMetricsBatchAsync(metrics, cancellationToken);

    public ValueTask<IReadOnlyList<MetricPoint>> QueryMetricsAsync(MetricQueryOptions queryOptions, CancellationToken cancellationToken = default)
        => _memory.QueryMetricsAsync(queryOptions, cancellationToken);

    public ValueTask<IReadOnlyList<string>> GetMetricNamesAsync(CancellationToken cancellationToken = default)
        => _memory.GetMetricNamesAsync(cancellationToken);

    ValueTask<IReadOnlyList<string>> IMetricNameStore.GetMetricNamesAsync(IReadOnlyCollection<string> serviceNames, CancellationToken cancellationToken)
        => ((IMetricNameStore)_memory).GetMetricNamesAsync(serviceNames, cancellationToken);

    public ValueTask StoreRuntimeSnapshotsBatchAsync(IReadOnlyList<RuntimeMetricsSnapshot> snapshots, CancellationToken cancellationToken = default)
        => _memory.StoreRuntimeSnapshotsBatchAsync(snapshots, cancellationToken);

    public ValueTask<IReadOnlyList<RuntimeMetricsSnapshot>> GetRuntimeSnapshotsAsync(DateTime? fromUtc, DateTime? toUtc, string? serviceName = null, string? environment = null, string? instanceId = null, int limit = 500, CancellationToken cancellationToken = default)
        => _memory.GetRuntimeSnapshotsAsync(fromUtc, toUtc, serviceName, environment, instanceId, limit, cancellationToken);

    public ValueTask StoreAlertAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default)
        => _memory.StoreAlertAsync(alert, cancellationToken);

    public ValueTask<bool> UpdateAlertStateAsync(string alertId, AlertState newState, string? acknowledgedBy = null, CancellationToken cancellationToken = default)
        => _memory.UpdateAlertStateAsync(alertId, newState, acknowledgedBy, cancellationToken);

    public ValueTask<IReadOnlyList<DiagnosticAlert>> QueryAlertsAsync(AlertQueryOptions queryOptions, CancellationToken cancellationToken = default)
        => _memory.QueryAlertsAsync(queryOptions, cancellationToken);

    public ValueTask<IReadOnlyList<DashboardDefinition>> GetDashboardsAsync(CancellationToken cancellationToken = default)
        => _memory.GetDashboardsAsync(cancellationToken);

    public ValueTask<DashboardDefinition?> GetDashboardByIdAsync(string dashboardId, CancellationToken cancellationToken = default)
        => _memory.GetDashboardByIdAsync(dashboardId, cancellationToken);

    public async ValueTask SaveDashboardAsync(DashboardDefinition dashboard, CancellationToken cancellationToken = default)
    {
        await _memory.SaveDashboardAsync(dashboard, cancellationToken).ConfigureAwait(false);
        await PersistDashboardsAtomicallyAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> DeleteDashboardAsync(string dashboardId, CancellationToken cancellationToken = default)
    {
        var deleted = await _memory.DeleteDashboardAsync(dashboardId, cancellationToken).ConfigureAwait(false);
        if (deleted)
        {
            await PersistDashboardsAtomicallyAsync(cancellationToken).ConfigureAwait(false);
        }
        return deleted;
    }

    private async Task PersistDashboardsAtomicallyAsync(CancellationToken cancellationToken)
    {
        var all = (await _memory.GetDashboardsAsync(cancellationToken).ConfigureAwait(false)).ToList();
        await WriteDocumentAsync(_dashboardsFilePath, all, RuntimeLensJsonContext.Default.ListDashboardDefinition, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces a file as a whole. The new version is complete before the old one goes away, so a crash never leaves a damaged file.
    /// Errors are reported: whoever saves a user or a dashboard has to know that it will be gone after a restart.
    /// </summary>
    private async Task WriteDocumentAsync<T>(string filePath, T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        if (_disposed) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);

        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            var tempFile = filePath + ".tmp";
            using (var stream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(bytes, 0, bytes.Length, CancellationToken.None).ConfigureAwait(false);
                await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (File.Exists(filePath)) File.Replace(tempFile, filePath, destinationBackupFileName: null);
            else File.Move(tempFile, filePath);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public ValueTask<IReadOnlyList<DashboardUser>> GetUsersAsync(CancellationToken cancellationToken = default)
    {
        var list = _users.Values
            .OrderByDescending(u => u.IsRoot)
            .ThenBy(u => u.CreatedAtUtc)
            .ToList();
        return new ValueTask<IReadOnlyList<DashboardUser>>(list);
    }

    public ValueTask<DashboardUser?> GetUserByIdAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return new ValueTask<DashboardUser?>((DashboardUser?)null);
        _users.TryGetValue(userId.Trim(), out var user);
        return new ValueTask<DashboardUser?>(user);
    }

    public ValueTask<DashboardUser?> GetUserByUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username)) return new ValueTask<DashboardUser?>((DashboardUser?)null);
        var trimmed = username.Trim();
        var user = _users.Values.FirstOrDefault(u => string.Equals(u.Username, trimmed, StringComparison.OrdinalIgnoreCase));
        return new ValueTask<DashboardUser?>(user);
    }

    public async ValueTask SaveUserAsync(DashboardUser user, CancellationToken cancellationToken = default)
    {
        if (_disposed || user is null || string.IsNullOrWhiteSpace(user.Username)) return;
        if (string.IsNullOrWhiteSpace(user.Id)) user.Id = Guid.NewGuid().ToString("N");
        var now = DateTime.UtcNow;
        if (user.CreatedAtUtc == default) user.CreatedAtUtc = now;
        user.UpdatedAtUtc = now;
        if (user.IsRoot)
        {
            user.AllServicesAccess = true;
            user.AllowedServices = new List<string>();
        }
        else if (!user.AllServicesAccess)
        {
            user.AllowedServices = (user.AllowedServices ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else
        {
            user.AllowedServices = new List<string>();
        }

        _users[user.Id] = user;
        await PersistUsersAtomicallyAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> DeleteUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(userId)) return false;
        if (!_users.TryGetValue(userId.Trim(), out var existing) || existing.IsRoot) return false;
        if (_users.TryRemove(existing.Id, out _))
        {
            await PersistUsersAtomicallyAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    private Task PersistUsersAtomicallyAsync(CancellationToken cancellationToken)
        => WriteDocumentAsync(
            _usersFilePath, _users.Values.OrderByDescending(u => u.IsRoot).ThenBy(u => u.CreatedAtUtc).ToList(), RuntimeLensJsonContext.Default.ListDashboardUser, cancellationToken);

    public async ValueTask StoreAuditEntryAsync(DashboardAuditEntry entry, CancellationToken cancellationToken = default)
    {
        if (_disposed || entry is null) return;
        if (string.IsNullOrWhiteSpace(entry.Id)) entry.Id = Guid.NewGuid().ToString("N");
        if (entry.TimestampUtc == default) entry.TimestampUtc = DateTime.UtcNow;

        _auditEntries.Enqueue(entry);
        while (_auditEntries.Count > 20_000) _auditEntries.TryDequeue(out _);

        var line = JsonSerializer.Serialize(entry, RuntimeLensJsonContext.Default.DashboardAuditEntry) + "\n";
        try
        {
            await AppendWithRotationAsync(_auditFilePath, line, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The line is written together with the next one. Signing in must stay possible while the disk is full.
        }
    }

    public ValueTask<AlertNotificationSettings?> GetNotificationSettingsAsync(CancellationToken cancellationToken = default)
        => _memory.GetNotificationSettingsAsync(cancellationToken);

    public async ValueTask SaveNotificationSettingsAsync(AlertNotificationSettings settings, CancellationToken cancellationToken = default)
    {
        if (_disposed || settings is null) return;
        settings.UpdatedAtUtc = DateTime.UtcNow;
        await _memory.SaveNotificationSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
        await WriteDocumentAsync(_notificationsFilePath, settings, RuntimeLensJsonContext.Default.AlertNotificationSettings, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<PagedQueryResult<DashboardAuditEntry>> QueryAuditEntriesAsync(AuditQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        queryOptions ??= new AuditQueryOptions();
        var page = Math.Max(1, queryOptions.Page);
        var pageSize = Math.Max(5, Math.Min(200, queryOptions.PageSize));

        IEnumerable<DashboardAuditEntry> seq = _auditEntries.ToArray();
        if (!string.IsNullOrWhiteSpace(queryOptions.Username))
        {
            var u = queryOptions.Username.Trim();
            seq = seq.Where(x => string.Equals(x.Username, u, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Action))
        {
            var a = queryOptions.Action.Trim();
            seq = seq.Where(x => string.Equals(x.Action, a, StringComparison.OrdinalIgnoreCase));
        }
        if (queryOptions.FromUtc.HasValue) seq = seq.Where(x => x.TimestampUtc >= queryOptions.FromUtc.Value);
        if (queryOptions.ToUtc.HasValue) seq = seq.Where(x => x.TimestampUtc <= queryOptions.ToUtc.Value);
        if (!string.IsNullOrWhiteSpace(queryOptions.Query))
        {
            var q = queryOptions.Query.Trim();
            seq = seq.Where(x =>
                x.Username.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                x.Action.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                x.Target.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                x.Details.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                x.IpAddress.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        var ordered = seq.OrderByDescending(x => x.TimestampUtc).ToList();
        return new ValueTask<PagedQueryResult<DashboardAuditEntry>>(new PagedQueryResult<DashboardAuditEntry>
        {
            Items = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
            TotalCount = ordered.Count,
            Page = page,
            PageSize = pageSize
        });
    }

    public async ValueTask PurgeExpiredAsync(RetentionPolicy policy, CancellationToken cancellationToken = default)
    {
        await _memory.PurgeExpiredAsync(policy, cancellationToken).ConfigureAwait(false);
        if (_disposed || policy is null) return;

        // 1. Time-based archive cleanup (when EnforceTimeRetention is enabled)
        try
        {
            if (policy.EnforceTimeRetention)
            {
                var maxWindow = policy.Traces > policy.Logs ? policy.Traces : policy.Logs;
                var cutoffUtc = DateTime.UtcNow - maxWindow;
                PruneExpiredArchives(_traceFilePath, cutoffUtc);
                PruneExpiredArchives(_logFilePath, cutoffUtc);
            }

            // 2. Disk-budget enforcement with low-watermark hysteresis
            if (policy.MaxDiskBytes > 0)
            {
                var ratio = policy.DiskLowWatermarkRatio < 0.50 ? 0.50 : policy.DiskLowWatermarkRatio > 0.98 ? 0.98 : policy.DiskLowWatermarkRatio;
                var targetBytes = (long)(policy.MaxDiskBytes * ratio);
                EnforceDiskBudget(policy.MaxDiskBytes, targetBytes);
            }
        }
        catch
        {
            // Retention disk cleanup errors are isolated
        }
    }

    private static void PruneExpiredArchives(string activeFilePath, DateTime cutoffUtc)
    {
        foreach (var file in EnumerateArchives(activeFilePath))
        {
            if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
            {
                try { File.Delete(file); } catch { }
            }
        }
    }

    private void EnforceDiskBudget(long maxDiskBytes, long targetBytes)
    {
        var total = ComputeTotalDiskBytes();
        if (total <= maxDiskBytes) return;

        // Delete oldest rotated archives across traces & logs until below low watermark
        var archives = EnumerateArchives(_traceFilePath)
            .Concat(EnumerateArchives(_logFilePath))
            .Select(path =>
            {
                try
                {
                    var fi = new FileInfo(path);
                    return (Path: path, fi.LastWriteTimeUtc, fi.Length);
                }
                catch
                {
                    return (Path: path, LastWriteTimeUtc: DateTime.MaxValue, Length: 0L);
                }
            })
            .OrderBy(x => x.LastWriteTimeUtc)
            .ToList();

        foreach (var item in archives)
        {
            if (total <= targetBytes) break;
            try
            {
                File.Delete(item.Path);
                total = Math.Max(0, total - item.Length);
            }
            catch
            {
            }
        }
    }

    private static IEnumerable<string> EnumerateArchives(string activeFilePath)
    {
        var dir = Path.GetDirectoryName(activeFilePath);
        if (string.IsNullOrEmpty(dir)) dir = Directory.GetCurrentDirectory();
        if (!Directory.Exists(dir)) yield break;

        var prefix = Path.GetFileNameWithoutExtension(activeFilePath) + ".";
        var ext = Path.GetExtension(activeFilePath);
        foreach (var file in Directory.GetFiles(dir, prefix + "*" + ext))
        {
            if (!file.Equals(activeFilePath, StringComparison.OrdinalIgnoreCase))
                yield return file;
        }
    }

    private long ComputeTotalDiskBytes()
    {
        long diskBytes = 0;
        try
        {
            if (File.Exists(_traceFilePath)) diskBytes += new FileInfo(_traceFilePath).Length;
            if (File.Exists(_logFilePath)) diskBytes += new FileInfo(_logFilePath).Length;
            if (File.Exists(_dashboardsFilePath)) diskBytes += new FileInfo(_dashboardsFilePath).Length;
            foreach (var f in EnumerateArchives(_traceFilePath)) diskBytes += new FileInfo(f).Length;
            foreach (var f in EnumerateArchives(_logFilePath)) diskBytes += new FileInfo(f).Length;
        }
        catch
        {
        }
        return diskBytes;
    }

    public async ValueTask<StorageStats> GetStorageStatsAsync(CancellationToken cancellationToken = default)
    {
        var stats = await _memory.GetStorageStatsAsync(cancellationToken).ConfigureAwait(false);
        stats.ProviderName = ProviderName;
        stats.EstimatedSizeBytes = ComputeTotalDiskBytes();
        return stats;
    }

    public async ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        await _memory.ClearAsync(cancellationToken).ConfigureAwait(false);
        if (_disposed) return;

        try
        {
            await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (File.Exists(_traceFilePath)) File.Delete(_traceFilePath);
                if (File.Exists(_logFilePath)) File.Delete(_logFilePath);
            }
            finally
            {
                _fileLock.Release();
            }
        }
        catch
        {
            // Ignore file deletion errors
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _fileLock.Dispose();
    }
}
