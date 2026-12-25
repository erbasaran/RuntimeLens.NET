# RuntimeLens.Integrations.EntityFrameworkCore

**Entity Framework Core SQL command and transaction profiling for [RuntimeLens](https://github.com/erbasaran/RuntimeLens.NET) — slow query detection, automatic SQL literal masking, and zero duplicate spans.**

Attach this package to any EF Core `DbContext` to surface SQL queries, durations, transaction commits/rollbacks, and database failures directly inside the RuntimeLens Trace Waterfall, Dependencies view, and Alerts engine.

> This package monitors the queries of **your application**. Where RuntimeLens stores its own telemetry is a separate choice, see the `RuntimeLens.Storage.*` packages.

## Installation

```bash
dotnet add package RuntimeLens.Integrations.EntityFrameworkCore
```

**Supported Target Frameworks:** `net8.0`, `net9.0`, `net10.0`, `net11.0`

## Key Capabilities

- **Command & transaction interceptors**: `RuntimeLensDbCommandInterceptor` and `RuntimeLensDbTransactionInterceptor` capture query latency, command type, database/provider metadata, transaction commit/rollback duration, and SQL exceptions.
- **Credential & PII safe by default**: Masks SQL string literals via `IDataMasker` and never captures `DbParameter` values or connection string credentials.
- **Zero duplicate SQL spans**: Automatically suppresses lower-level ADO.NET `DiagnosticSourceListener` events while EF Core interceptors run.
- **Built-in SQL metrics**: Publishes `db.efcore.queries`, `db.efcore.duration`, and `db.efcore.transaction.duration` into the RuntimeLens metrics registry.

## Quick Start

```csharp
using Microsoft.EntityFrameworkCore;
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Integrations.EntityFrameworkCore;

builder.Services.AddRuntimeLens();

builder.Services.AddRuntimeLensEntityFrameworkCore(opt =>
{
    opt.SlowQueryThresholdMs = 300;
    opt.CaptureCommandText = true;
    opt.TrackTransactions = true;
    opt.SuppressDiagnosticSourceDuplicates = true;
});

builder.Services.AddDbContext<AppDbContext>((sp, options) =>
{
    options.UseSqlServer(builder.Configuration.GetConnectionString("Default"))
           .AddRuntimeLensInterceptors(sp);
});
```

## Options (`EfCoreInstrumentationOptions`)

| Option | Default | Description |
|---|---|---|
| `SlowQueryThresholdMs` | `300.0` | Flags commands exceeding this latency threshold with `db.slow=true` |
| `CaptureCommandText` | `true` | Records masked SQL command text (parameter values are never captured) |
| `TrackTransactions` | `true` | Captures transaction commit, rollback, and failure spans |
| `SuppressDiagnosticSourceDuplicates` | `true` | Prevents duplicate ADO.NET spans for EF Core commands |

## Documentation & Source

- [GitHub Repository](https://github.com/erbasaran/RuntimeLens.NET)
- [Configuration Reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md)
