# RuntimeLens.Storage.PostgreSql

**Keeps the telemetry of [RuntimeLens](https://github.com/erbasaran/RuntimeLens.NET) in a PostgreSQL database, shared by all instances of your applications.**

This package decides where RuntimeLens stores its own traces, logs, metrics, alerts, dashboards, and users. It is not needed to monitor an application that uses PostgreSQL: the queries of the application are recorded without this package.

## When to Use It

| Situation | Storage |
|---|---|
| Several instances, or an existing server with backup and operations | this package |
| One instance or a central collector without a database server | `RuntimeLens.Storage.SQLite` |
| Development and short-lived containers | built-in memory storage |

## Quick Start

```bash
dotnet add package RuntimeLens.Storage.PostgreSql
```

```csharp
using RuntimeLens.Storage.PostgreSql;

builder.Services.AddRuntimeLens();
builder.Services.AddRuntimeLensPostgreSqlStorage(builder.Configuration.GetConnectionString("Telemetry")!);
```

The tables are created on first use. **Requirements:** PostgreSQL 12 or later. **Target frameworks:** `net8.0`, `net9.0`, `net10.0`, `net11.0`. **Driver:** `Npgsql`.

## Options (`PostgreSqlStorageOptions`)

| Option | Default | Description |
|---|---|---|
| `ConnectionString` | | Connection to the telemetry database |
| `DataSource` | | Existing `NpgsqlDataSource` to use instead of a connection string, for example with rotating passwords |
| `Schema` | first schema of the search path | Schema of the tables |
| `TablePrefix` | `rl_` | Start of all table names |
| `AutoCreateSchema` | `true` | Creates missing tables and indexes on first use |
| `EnablePayloadCompression` | `true` | Compresses the details of spans and logs |
| `CommandTimeoutSeconds` | `30` | Time limit of one command |

**Restricted logins:** set `AutoCreateSchema = false` and deploy the script returned by `new PostgreSqlStorageProvider(options).GetSchemaScript()`.

## Behavior

- Telemetry is written in batches by a background worker. Requests never wait for the database.
- If the database is unavailable, batches are repeated. When the queue is full, telemetry is dropped and counted.
- Age and size limits come from `options.Retention`.
- RuntimeLens never records its own queries.

## Documentation

- [Configuration reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md#4-database-servers-postgresql-sql-server-and-oracle)
- [GitHub repository](https://github.com/erbasaran/RuntimeLens.NET)
