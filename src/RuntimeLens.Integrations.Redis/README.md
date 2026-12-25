# RuntimeLens.Integrations.Redis

**`StackExchange.Redis` command profiling for [RuntimeLens](https://github.com/erbasaran/RuntimeLens.NET) — accurate latencies, slow command detection, timeout/error capture, and credential-safe diagnostics.**

One line records every command of your registered connections, including those of caching and locking libraries, in the trace that caused it. Your code keeps using `IDatabase` as before.

## Installation

```bash
dotnet add package RuntimeLens.Integrations.Redis
```

**Supported Target Frameworks:** `netstandard2.0`, `net8.0`, `net9.0`, `net10.0`, `net11.0`

## Quick Start

```csharp
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Integrations.Redis;
using StackExchange.Redis;

builder.Services.AddSingleton<IConnectionMultiplexer>(
    _ => ConnectionMultiplexer.Connect(builder.Configuration.GetConnectionString("Redis")!));

builder.Services.AddRuntimeLens();
builder.Services.AddRuntimeLensRedis();
```

All commands of all registered `IConnectionMultiplexer` services are recorded through the profiling API of StackExchange.Redis. The order of the registrations does not matter, and an unreachable Redis server does not delay the start.

### Distributed cache

`AddStackExchangeRedisCache` creates its own connection. Hand it the profiler:

```csharp
builder.Services.AddStackExchangeRedisCache(cache => cache.Configuration = redisConnectionString);
builder.Services.AddOptions<RedisCacheOptions>()
    .Configure<RuntimeLensRedisProfiler>((cache, profiler) => cache.ProfilingSession = profiler.GetSession!);
```

### Single operations with key names

The profiling API reports commands without their keys. Where the key matters, use the wrapper:

```csharp
public sealed class SessionCache(RuntimeLensRedisClient redis)
{
    public Task<RedisValue> GetSessionAsync(string id) => redis.StringGetAsync($"session:{id}");
}
```

## Good to Know

- Commands are converted once per second in the background. The calling code is not delayed.
- Slow commands and timeouts trigger the slow-Redis alert rule.
- Only host, port, command, and masked key names are recorded, never values or credentials.
- A connection supports one profiler. If OpenTelemetry's Redis instrumentation is attached to the same connection, only one of both receives the commands.

## Options (`RedisInstrumentationOptions`)

| Option | Default | Description |
|---|---|---|
| `SlowCommandThresholdMs` | `100.0` | Flags commands slower than this threshold with `redis.slow=true` |
| `CaptureKeyNames` | `true` | Attaches masked Redis key names to captured spans |
| `MaxKeyLength` | `128` | Maximum captured key length before truncation |

## Documentation & Source

- [GitHub Repository](https://github.com/erbasaran/RuntimeLens.NET)
- [Configuration Reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md)
