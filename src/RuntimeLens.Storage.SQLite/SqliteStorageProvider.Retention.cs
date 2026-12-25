using System.Globalization;
using Microsoft.Data.Sqlite;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;

namespace RuntimeLens.Storage.SQLite;

public sealed partial class SqliteStorageProvider
{
    public async ValueTask PurgeExpiredAsync(RetentionPolicy policy, CancellationToken cancellationToken = default)
    {
        if (_disposed || policy is null) return;

        var now = DateTime.UtcNow;
        Exception? error = null;
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (policy.EnforceTimeRetention) PurgeByTime(now, policy, Run);

            // Disabled by default for persistent stores, for which time and disk space are the limits
            if (policy.EnforceRowCaps) Run(() => EnforceRowCapsInternal(policy));

            var maxDiskBytes = _options.MaxDiskBytes ?? policy.MaxDiskBytes;
            if (maxDiskBytes > 0) Run(() => EnforceDiskBudgetInternal(maxDiskBytes, (long)(maxDiskBytes * ClampRatio(policy.DiskLowWatermarkRatio))));

            Run(() =>
            {
                using var metaConn = OpenMetaConnection();
                RunMaintenancePragmas(metaConn, truncateWal: false, pages: 400);
            });
        }
        finally
        {
            _writeLock.Release();
        }

        // Reported after all steps have run, so that one damaged or locked file does not let the others grow without limit.
        if (error != null) throw new InvalidOperationException($"Some expired telemetry could not be removed: {error.Message}", error);

        void Run(Action step)
        {
            try
            {
                step();
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                error ??= ex;
            }
        }
    }

    private void PurgeByTime(DateTime now, RetentionPolicy policy, Action<Action> run)
    {
        var longestWindow = MaxTimeSpan(policy.Traces, policy.Logs, policy.Metrics, policy.RuntimeSnapshots);
        var oldestAllowedUtc = RetentionWindow.GetCutoff(now, longestWindow);

        if (_partitioned)
        {
            var shortestWindow = new[] { policy.Traces, policy.Logs, policy.Metrics, policy.RuntimeSnapshots }.Min();
            foreach (var partition in _partitions.Values.OrderBy(p => p.DayUtc).ToList())
            {
                if (oldestAllowedUtc - partition.DayUtc >= TimeSpan.FromDays(1))
                {
                    // The whole day has expired: deleting the file is instant.
                    run(() => DropPartition(partition));
                }
                else if (now - partition.DayUtc > shortestWindow && File.Exists(partition.FilePath))
                {
                    // Only some kinds of telemetry or some hours of the day have expired.
                    run(() =>
                    {
                        using var conn = OpenPartition(partition);
                        DeleteExpiredTelemetryRows(conn, now, policy);
                        RunMaintenancePragmas(conn, truncateWal: false, pages: 400);
                    });
                }
            }
        }

        if (!_partitioned || _hasLegacyMetaTelemetry)
        {
            run(() =>
            {
                using var conn = OpenPartition(_primaryTelemetry);
                DeleteExpiredTelemetryRows(conn, now, policy);
            });
        }

        run(() =>
        {
            using var conn = OpenMetaConnection();
            using var tx = conn.BeginTransaction();
            ExecDelete(conn, tx, "DELETE FROM alert_history WHERE timestamp_utc < $cutoff;", "$cutoff", FormatUtc(RetentionWindow.GetCutoff(now, policy.Alerts)));
            for (var i = 0; i < SpanRollupAggregator.DefaultResolutions.Length; i++)
            {
                var retention = SpanRollupAggregator.DefaultRetention[i];
                var cutoff = retention == TimeSpan.MaxValue ? oldestAllowedUtc : now - retention;
                ExecDelete(conn, tx, $"DELETE FROM span_rollups WHERE resolution_seconds = {SpanRollupAggregator.DefaultResolutions[i].ToString(CultureInfo.InvariantCulture)} AND bucket_utc < $cutoff;", "$cutoff", FormatUtc(cutoff));
            }
            tx.Commit();
        });
    }

    private static void DeleteExpiredTelemetryRows(SqliteConnection conn, DateTime now, RetentionPolicy policy)
    {
        using var tx = conn.BeginTransaction();
        ExecDelete(conn, tx, "DELETE FROM traces WHERE start_timestamp_utc < $cutoff;", "$cutoff", FormatUtc(RetentionWindow.GetCutoff(now, policy.Traces)));
        ExecDelete(conn, tx, "DELETE FROM logs WHERE timestamp_utc < $cutoff;", "$cutoff", FormatUtc(RetentionWindow.GetCutoff(now, policy.Logs)));
        ExecDelete(conn, tx, "DELETE FROM metrics WHERE timestamp_utc < $cutoff;", "$cutoff", FormatUtc(RetentionWindow.GetCutoff(now, policy.Metrics)));
        ExecDelete(conn, tx, "DELETE FROM runtime_snapshots WHERE timestamp_utc < $cutoff;", "$cutoff", FormatUtc(RetentionWindow.GetCutoff(now, policy.RuntimeSnapshots)));
        tx.Commit();
    }

    private void EnforceRowCapsInternal(RetentionPolicy policy)
    {
        if (!_partitioned)
        {
            using var conn = OpenPartition(_primaryTelemetry);
            using var tx = conn.BeginTransaction();
            ExecIndexedCapDelete(conn, tx, "traces", "start_timestamp_utc", Math.Max(100, policy.MaxTraces));
            ExecIndexedCapDelete(conn, tx, "logs", "timestamp_utc", Math.Max(100, policy.MaxLogs));
            ExecIndexedCapDelete(conn, tx, "metrics", "timestamp_utc", Math.Max(100, policy.MaxMetrics));
            ExecIndexedCapDelete(conn, tx, "runtime_snapshots", "timestamp_utc", Math.Max(60, policy.MaxRuntimeSnapshots));
            ExecIndexedCapDelete(conn, tx, "alert_history", "timestamp_utc", Math.Max(50, policy.MaxAlerts));
            tx.Commit();
            return;
        }

        // Across daily partitions, walk newest-to-oldest and trim excess rows beyond cumulative cap
        var parts = _partitions.Values.Where(p => File.Exists(p.FilePath)).OrderByDescending(p => p.DayUtc).ToList();
        TrimPartitionedTableCap(parts, "traces", "start_timestamp_utc", Math.Max(100, policy.MaxTraces));
        TrimPartitionedTableCap(parts, "logs", "timestamp_utc", Math.Max(100, policy.MaxLogs));
        TrimPartitionedTableCap(parts, "metrics", "timestamp_utc", Math.Max(100, policy.MaxMetrics));
        TrimPartitionedTableCap(parts, "runtime_snapshots", "timestamp_utc", Math.Max(60, policy.MaxRuntimeSnapshots));

        using var metaConn = OpenMetaConnection();
        using var metaTx = metaConn.BeginTransaction();
        ExecIndexedCapDelete(metaConn, metaTx, "alert_history", "timestamp_utc", Math.Max(50, policy.MaxAlerts));
        metaTx.Commit();
    }

    private void TrimPartitionedTableCap(List<PartitionEntry> newestFirst, string table, string tsColumn, int cap)
    {
        var remaining = cap;
        for (var i = 0; i < newestFirst.Count; i++)
        {
            using var conn = OpenPartition(newestFirst[i]);
            using var countCmd = conn.CreateCommand();
            countCmd.CommandText = $"SELECT COUNT(1) FROM {table};";
            var count = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            if (remaining <= 0)
            {
                if (count > 0)
                {
                    using var del = conn.CreateCommand();
                    del.CommandText = $"DELETE FROM {table};";
                    del.ExecuteNonQuery();
                }
            }
            else if (count > remaining)
            {
                using var tx = conn.BeginTransaction();
                ExecIndexedCapDelete(conn, tx, table, tsColumn, remaining);
                tx.Commit();
                remaining = 0;
            }
            else
            {
                remaining -= count;
            }
        }
    }

    private const int MaxTrimAttempts = 4;
    private const double MinTrimFraction = 0.02;
    private const double MaxTrimFraction = 0.5;

    /// <summary>Pages returned to the operating system in one step (64 MB).</summary>
    private const int VacuumPages = 16384;

    private void EnforceDiskBudgetInternal(long maxDiskBytes, long targetBytes)
    {
        if (GetTotalDiskBytes() <= maxDiskBytes) return;

        // Write-ahead logs count towards the budget, but most of their pages repeat what the database files contain anyway.
        TruncateWriteAheadLogs();
        var total = GetTotalDiskBytes();
        if (total <= maxDiskBytes) return;

        // 1. Fastest path: in partitioned mode, drop oldest whole daily partition shards until below low watermark
        if (_partitioned)
        {
            var oldestFirst = _partitions.Values
                .Where(p => File.Exists(p.FilePath))
                .OrderBy(p => p.DayUtc)
                .ToList();

            var activeCount = oldestFirst.Count;
            foreach (var p in oldestFirst)
            {
                if (total <= targetBytes || activeCount <= 1) break;
                var shardSize = GetSingleDbDiskBytes(p.FilePath);
                DropPartition(p);
                activeCount--;
                total = Math.Max(0, total - shardSize);
            }

            if (total <= targetBytes) return;
        }

        // 2. Single remaining active partition (or single-file DB) still exceeds budget: remove its oldest rows
        var active = _partitioned
            ? _partitions.Values.Where(p => File.Exists(p.FilePath)).OrderByDescending(p => p.DayUtc).FirstOrDefault()
            : _primaryTelemetry;

        if (active is null) return;

        using var conn = OpenPartition(active);
        var freeBytes = ReleaseFreePages(conn);
        if (GetTotalDiskBytes() - freeBytes <= maxDiskBytes) return;

        for (var attempt = 0; attempt < MaxTrimAttempts; attempt++)
        {
            var excess = GetTotalDiskBytes() - freeBytes - targetBytes;
            if (excess <= 0) break;

            // Only as much as necessary: every removed row is telemetry that somebody may still be looking for.
            var used = Math.Max(1, GetSingleDbDiskBytes(active.FilePath) - freeBytes);
            var fraction = Math.Min(MaxTrimFraction, Math.Max(MinTrimFraction, (double)excess / used));
            using (var trimTx = conn.BeginTransaction())
            {
                TrimOldestPercentIndexed(conn, trimTx, "traces", "start_timestamp_utc", fraction);
                TrimOldestPercentIndexed(conn, trimTx, "logs", "timestamp_utc", fraction);
                TrimOldestPercentIndexed(conn, trimTx, "metrics", "timestamp_utc", fraction);
                TrimOldestPercentIndexed(conn, trimTx, "runtime_snapshots", "timestamp_utc", fraction);
                trimTx.Commit();
            }

            freeBytes = ReleaseFreePages(conn);
        }
    }

    /// <summary>
    /// Returns the space of deleted rows to the operating system, in steps that keep the write-ahead log small. Files created without
    /// incremental vacuum keep it for new rows.
    /// </summary>
    /// <returns>Bytes inside the file that are free but could not be returned.</returns>
    private static long ReleaseFreePages(SqliteConnection conn)
    {
        var free = ScalarLong(conn, "PRAGMA freelist_count;");
        while (free > 0)
        {
            try
            {
                Execute(conn, $"PRAGMA incremental_vacuum({VacuumPages.ToString(CultureInfo.InvariantCulture)});");
                Execute(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
            }
            catch (SqliteException)
            {
                // Another process is using the file. The next sweep continues.
                break;
            }

            var left = ScalarLong(conn, "PRAGMA freelist_count;");
            if (left >= free) break;
            free = left;
        }

        Execute(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
        return free * ScalarLong(conn, "PRAGMA page_size;");
    }

    private void TruncateWriteAheadLogs()
    {
        foreach (var entry in _partitions.Values.Append(_primaryTelemetry))
        {
            if (!File.Exists(entry.FilePath + "-wal")) continue;
            using var conn = OpenPartition(entry);
            Execute(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
        }
    }

    private static void TrimOldestPercentIndexed(SqliteConnection conn, SqliteTransaction tx, string table, string tsColumn, double fraction)
    {
        using var countCmd = conn.CreateCommand();
        countCmd.Transaction = tx;
        countCmd.CommandText = $"SELECT COUNT(1) FROM {table};";
        var total = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (total <= 1) return;

        var removeCount = Math.Max(1L, (long)(total * fraction));
        using var cutoffCmd = conn.CreateCommand();
        cutoffCmd.Transaction = tx;
        cutoffCmd.CommandText = $"SELECT {tsColumn} FROM {table} ORDER BY {tsColumn} ASC LIMIT 1 OFFSET $offset;";
        cutoffCmd.Parameters.AddWithValue("$offset", removeCount - 1);

        var cutoffObj = cutoffCmd.ExecuteScalar();
        if (cutoffObj is string cutoffTs && !string.IsNullOrEmpty(cutoffTs))
        {
            ExecDelete(conn, tx, $"DELETE FROM {table} WHERE {tsColumn} <= $cutoff;", "$cutoff", cutoffTs);
        }
    }

    private static void ExecIndexedCapDelete(SqliteConnection conn, SqliteTransaction tx, string table, string tsColumn, int cap)
    {
        using var cutoffCmd = conn.CreateCommand();
        cutoffCmd.Transaction = tx;
        cutoffCmd.CommandText = $"SELECT {tsColumn} FROM {table} ORDER BY {tsColumn} DESC LIMIT 1 OFFSET $offset;";
        cutoffCmd.Parameters.AddWithValue("$offset", Math.Max(50, cap));
        var cutoffObj = cutoffCmd.ExecuteScalar();
        if (cutoffObj is string cutoffTs && !string.IsNullOrEmpty(cutoffTs))
        {
            ExecDelete(conn, tx, $"DELETE FROM {table} WHERE {tsColumn} < $cutoff;", "$cutoff", cutoffTs);
        }
    }

    private static void ExecDelete(SqliteConnection conn, SqliteTransaction tx, string sql, string paramName, object val)
    {
        using var c = conn.CreateCommand();
        c.Transaction = tx;
        c.CommandText = sql;
        c.Parameters.AddWithValue(paramName, val);
        c.ExecuteNonQuery();
    }

    private static void RunMaintenancePragmas(SqliteConnection conn, bool truncateWal, int pages)
    {
        try
        {
            using var maint = conn.CreateCommand();
            var checkpoint = truncateWal ? "TRUNCATE" : "PASSIVE";
            maint.CommandText = $"PRAGMA incremental_vacuum({pages}); PRAGMA optimize; PRAGMA wal_checkpoint({checkpoint});";
            maint.ExecuteNonQuery();
        }
        catch
        {
        }
    }

    /// <summary>Deletes the files of a day. A file that is still in use stays registered, so the next sweep tries again.</summary>
    private void DropPartition(PartitionEntry entry)
    {
        _partitions.TryRemove(entry.DayKey, out _);

        // Release pooled OS file handles before deleting files (crucial on Windows)
        try
        {
            using var poolConn = new SqliteConnection(entry.ConnectionString);
            SqliteConnection.ClearPool(poolConn);
        }
        catch
        {
        }

        TryDeleteFile(entry.FilePath);
        if (File.Exists(entry.FilePath))
        {
            _partitions.TryAdd(entry.DayKey, entry);
            return;
        }

        TryDeleteFile(entry.FilePath + "-wal");
        TryDeleteFile(entry.FilePath + "-shm");
    }

    public async ValueTask<StorageStats> GetStorageStatsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return new StorageStats { ProviderName = ProviderName };

        long traceCount = 0;
        long logCount = 0;
        long metricCount = 0;
        long runtimeCount = 0;
        long alertCount = 0;
        long dashboardCount = 0;

        using (var metaConn = OpenMetaConnection())
        using (var metaCmd = metaConn.CreateCommand())
        {
            metaCmd.CommandText = "SELECT (SELECT COUNT(1) FROM alert_history), (SELECT COUNT(1) FROM dashboards);";
            using var reader = await metaCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                alertCount = reader.GetInt64(0);
                dashboardCount = reader.GetInt64(1);
            }
        }

        foreach (var partition in ResolvePartitions(null, null))
        {
            using var conn = OpenPartition(partition);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT
    (SELECT COUNT(1) FROM traces),
    (SELECT COUNT(1) FROM logs),
    (SELECT COUNT(1) FROM metrics),
    (SELECT COUNT(1) FROM runtime_snapshots);";
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                traceCount += reader.GetInt64(0);
                logCount += reader.GetInt64(1);
                metricCount += reader.GetInt64(2);
                runtimeCount += reader.GetInt64(3);
            }
        }

        return new StorageStats
        {
            ProviderName = ProviderName,
            TraceCount = traceCount,
            LogCount = logCount,
            MetricCount = metricCount,
            RuntimeSnapshotCount = runtimeCount,
            AlertCount = alertCount,
            DashboardCount = dashboardCount,
            EstimatedSizeBytes = GetTotalDiskBytes(),
            PartitionCount = _partitioned ? Math.Max(1, _partitions.Count) : 1
        };
    }

    public async ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _traceDayCache.Clear();
            _rollups.Clear();

            if (_partitioned)
            {
                foreach (var p in _partitions.Values.ToList())
                {
                    DropPartition(p);
                }
            }

            using var conn = _partitioned ? OpenMetaConnection() : OpenPartition(_primaryTelemetry);
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = _partitioned
                ? "DELETE FROM alert_history; DELETE FROM span_rollups;"
                : "DELETE FROM traces; DELETE FROM logs; DELETE FROM metrics; DELETE FROM runtime_snapshots; DELETE FROM alert_history; DELETE FROM span_rollups;";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            if (_hasLegacyMetaTelemetry)
            {
                using var legCmd = conn.CreateCommand();
                legCmd.Transaction = tx;
                legCmd.CommandText = "DELETE FROM traces; DELETE FROM logs; DELETE FROM metrics; DELETE FROM runtime_snapshots;";
                await legCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                _hasLegacyMetaTelemetry = false;
            }

            tx.Commit();
            RunMaintenancePragmas(conn, truncateWal: true, pages: 4096);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private long GetTotalDiskBytes()
    {
        long total = GetSingleDbDiskBytes(_metaFilePath);
        if (_partitioned)
        {
            foreach (var p in _partitions.Values)
            {
                total += GetSingleDbDiskBytes(p.FilePath);
            }
        }
        return total;
    }

    private static long GetSingleDbDiskBytes(string filePath)
    {
        long total = 0;
        try
        {
            if (File.Exists(filePath)) total += new FileInfo(filePath).Length;
            if (File.Exists(filePath + "-wal")) total += new FileInfo(filePath + "-wal").Length;
            if (File.Exists(filePath + "-shm")) total += new FileInfo(filePath + "-shm").Length;
        }
        catch
        {
        }
        return total;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }

    private static TimeSpan MaxTimeSpan(TimeSpan a, TimeSpan b, TimeSpan c, TimeSpan d)
    {
        var max = a > b ? a : b;
        if (c > max) max = c;
        if (d > max) max = d;
        return max;
    }

    private static double ClampRatio(double ratio)
        => ratio < 0.50 ? 0.50 : ratio > 0.98 ? 0.98 : ratio;
}
