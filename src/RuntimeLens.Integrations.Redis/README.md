# RuntimeLens.Integrations.Redis

**`StackExchange.Redis` command profiling for [RuntimeLens](https://github.com/erbasaran/RuntimeLens.NET) — accurate latencies, slow command detection, timeout/error capture, and credential-safe diagnostics.**

Wrap `StackExchange.Redis` calls with `RuntimeLensRedisClient` or `database.WithRuntimeLens(runtimeLens)` to inspect every Redis operation in the RuntimeLens Trace Waterfall, Dependencies view, and Alerts engine.

## Installation

```bash
dotnet add package RuntimeLens.Integrations.Redis
```

**Supported Target Frameworks:** `netstandard2.0`, `net8.0`, `net9.0`, `net10.0`

## Key Capabilities

- **Correlated command spans**: Profiles `StringGetAsync`, `StringSetAsync`, `KeyDeleteAsync`, `KeyExistsAsync`, `HashGetAsync`, `HashSetAsync`, and generic `ExecuteAsync<T>` operations attached directly to the active trace.
- **Slow & timeout alerting**: Flags operations exceeding `SlowCommandThresholdMs`, tracks `RedisTimeoutException` / `TimeoutException`, and triggers RuntimeLens slow-Redis alert rules automatically.
- **Credential-safe telemetry**: Records only `host:port` endpoints and masked/bounded key names — connection strings, ACL users, and passwords are never logged.
- **Built-in Redis metrics**: Records `redis.commands` and `redis.duration` tagged by command name.

## Quick Start

```csharp
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Integrations.Redis;
using StackExchange.Redis;

builder.Services.AddSingleton<IConnectionMultiplexer>(
    _ => ConnectionMultiplexer.Connect(builder.Configuration.GetConnectionString("Redis")!));

builder.Services.AddRuntimeLens();
builder.Services.AddRuntimeLensRedis(opt =>
{
    opt.SlowCommandThresholdMs = 100;
    opt.CaptureKeyNames = true;
    opt.MaxKeyLength = 128;
});
```

Inject `RuntimeLensRedisClient` (or call `database.WithRuntimeLens(runtimeLens)` on any `IDatabase`):

```csharp
public sealed class SessionCache(RuntimeLensRedisClient redis)
{
    public Task<RedisValue> GetSessionAsync(string sessionId)
        => redis.StringGetAsync($"session:{sessionId}");

    public Task<bool> SaveSessionAsync(string sessionId, string payload)
        => redis.StringSetAsync($"session:{sessionId}", payload, TimeSpan.FromMinutes(30));
}
```

## Options (`RedisInstrumentationOptions`)

| Option | Default | Description |
|---|---|---|
| `SlowCommandThresholdMs` | `100.0` | Flags commands slower than this threshold with `redis.slow=true` |
| `CaptureKeyNames` | `true` | Attaches masked Redis key names to captured spans |
| `MaxKeyLength` | `128` | Maximum captured key length before truncation |

## Documentation & Source

- [GitHub Repository](https://github.com/erbasaran/RuntimeLens.NET)
- [Configuration Reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md)
