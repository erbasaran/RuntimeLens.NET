# RuntimeLens.Storage.SQLite

**High-volume, daily time-partitioned embedded SQLite storage provider for [RuntimeLens](https://github.com/erbasaran/RuntimeLens.NET) — built for millions of requests per day with zero external database server.**

Persists traces, structured logs, metrics, runtime snapshots, alert history, custom dashboards, multi-channel notification settings, users (with per-service access scopes), and audit logs inside self-contained WAL-mode SQLite databases.

## Installation

```bash
dotnet add package RuntimeLens.Storage.SQLite
```

**Supported Target Frameworks:** `netstandard2.0`, `net8.0`, `net9.0`, `net10.0`

## Why Use `RuntimeLens.Storage.SQLite`?

- **Zero external database**: Self-contained native SQLite (`SQLitePCLRaw.bundle_e_sqlite3`) embedded directly inside your .NET process.
- **Engineered for high volume (1M+ req/day × 365 days)**:
  - **Daily time-partitioned shards** (`<name>.yyyy-MM-dd.db`) keep active B-tree indexes compact and prevent write amplification over months of retention.
  - **Transparent GZip payload compression** (payloads ≥ 384 bytes) cuts disk usage by ~70–80%.
  - **Pre-aggregated hourly rollups** (`rollup_hourly`) serve 30-day and 365-day dashboard overviews in <10 ms.
- **O(1) instant retention & disk-budget enforcement**:
  - Governed by `options.Retention` as the single source of truth (`KeepForDays(365).MaxDiskSizeGb(50)` — whichever comes first) with 85% low-watermark hysteresis.
  - Expired or over-budget daily shards are dropped instantly via `File.Delete` with zero `VACUUM` lock stalls.
- **Unlocks full Dashboard persistence & security**: Implements `IRuntimeLensUserStore`, `INotificationConfigStore`, and `ITelemetryRollupStore` — automatically enabling interactive Login + ALTCHA, Root Admin, service-scoped users, self-service Profile, Audit Log, and live notification channel persistence (with automatic idempotent schema migrations on upgrades).

## Quick Start

```csharp
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Storage.SQLite;

builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = "PaymentsApi";

    // Retain up to 365 days OR 50 GB on disk (whichever comes first)
    options.Retention.KeepForDays(365).MaxDiskSizeGb(50);

    // Or apply the tuned 1M req/day high-volume pipeline + retention preset:
    // options.UseHighVolumePreset(retentionDays: 365, maxDiskGb: 50);

    // Or size-only FIFO retention (no time expiry):
    // options.Retention.UnlimitedTime().MaxDiskSizeGb(5);
});

builder.Services.AddRuntimeLensSqliteStorage(sqlite =>
{
    sqlite.FilePath = "data/runtimelens.db";
    sqlite.EnableWalMode = true;
    sqlite.EnableTimePartitioning = true;
    sqlite.EnablePayloadCompression = true;
    sqlite.CacheSizeKb = 16384;                // 16 MB page cache
    sqlite.MmapSizeBytes = 128L * 1024 * 1024; // 128 MB memory-mapped reads
});
```

One-line shorthand:

```csharp
builder.Services.AddRuntimeLensSqliteStorage("data/runtimelens.db");
```

## Options (`SqliteStorageOptions`)

| Option | Default | Description |
|---|---|---|
| `FilePath` | `"runtimelens.db"` | Path to the primary SQLite metadata DB (host on local SSD, not SMB/NFS shares) |
| `EnableWalMode` | `true` | Concurrent reader access alongside background batch writers |
| `EnableTimePartitioning` | `true` | Stores telemetry in daily sibling shards (`<name>.yyyy-MM-dd.db`) for O(1) retention drops |
| `EnablePayloadCompression` | `true` | Transparently GZip-compresses payloads ≥ 384 bytes |
| `BusyTimeoutMs` | `5000` | Lock wait timeout in milliseconds |
| `CacheSizeKb` | `16384` | SQLite page cache size in KiB (16 MB) |
| `MmapSizeBytes` | `134217728` (128 MB) | Memory-mapped I/O window for fast analytical scans |
| `MaxDiskBytes` | `null` | Optional SQLite-only override; when `null`, inherits `options.Retention.MaxDiskBytes` |

## Documentation & Source

- [GitHub Repository](https://github.com/erbasaran/RuntimeLens.NET)
- [Configuration Reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md)
- [Central Collector & Docker Guide](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CENTRAL_COLLECTOR.md)
- [Benchmarks](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/BENCHMARKS.md)
