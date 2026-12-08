using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;
using StackExchange.Redis;

namespace RuntimeLens.Integrations.Redis;

/// <summary>
/// Options controlling StackExchange.Redis command profiling.
/// </summary>
public sealed class RedisInstrumentationOptions
{
    public double SlowCommandThresholdMs { get; set; } = 100.0;
    public bool CaptureKeyNames { get; set; } = true;
    public int MaxKeyLength { get; set; } = 128;
}

/// <summary>
/// Instrumented Redis client helper wrapping <see cref="IDatabase"/> commands with accurate duration,
/// slow/failed/timeout tracking, trace correlation, duplicate suppression, and credential-safe endpoint tagging.
/// </summary>
public sealed class RuntimeLensRedisClient
{
    private readonly IDatabase _database;
    private readonly IRuntimeLens _engine;
    private readonly RedisInstrumentationOptions _options;
    private readonly string _safeEndpoint;

    public IDatabase InnerDatabase => _database;

    public RuntimeLensRedisClient(IDatabase database, IRuntimeLens engine, RedisInstrumentationOptions? options = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options ?? new RedisInstrumentationOptions();
        _safeEndpoint = ExtractSafeEndpoint(database.Multiplexer);
    }

    public Task<RedisValue> StringGetAsync(RedisKey key, CommandFlags flags = CommandFlags.None)
        => ExecuteAsync("GET", key.ToString(), () => _database.StringGetAsync(key, flags));

    public Task<bool> StringSetAsync(RedisKey key, RedisValue value, TimeSpan? expiry = null, When when = When.Always, CommandFlags flags = CommandFlags.None)
        => ExecuteAsync("SET", key.ToString(), () => _database.StringSetAsync(key, value, expiry, when, flags));

    public Task<bool> KeyDeleteAsync(RedisKey key, CommandFlags flags = CommandFlags.None)
        => ExecuteAsync("DEL", key.ToString(), () => _database.KeyDeleteAsync(key, flags));

    public Task<bool> KeyExistsAsync(RedisKey key, CommandFlags flags = CommandFlags.None)
        => ExecuteAsync("EXISTS", key.ToString(), () => _database.KeyExistsAsync(key, flags));

    public Task<RedisValue> HashGetAsync(RedisKey key, RedisValue hashField, CommandFlags flags = CommandFlags.None)
        => ExecuteAsync("HGET", $"{key}:{hashField}", () => _database.HashGetAsync(key, hashField, flags));

    public Task<bool> HashSetAsync(RedisKey key, RedisValue hashField, RedisValue value, When when = When.Always, CommandFlags flags = CommandFlags.None)
        => ExecuteAsync("HSET", $"{key}:{hashField}", () => _database.HashSetAsync(key, hashField, value, when, flags));

    public async Task<T> ExecuteAsync<T>(string commandName, string? key, Func<Task<T>> operation)
    {
        if (operation is null) throw new ArgumentNullException(nameof(operation));

        var coreEngine = _engine as RuntimeLensEngine;
        if (coreEngine != null && !coreEngine.Options.EnableRedisTracking)
        {
            return await operation().ConfigureAwait(false);
        }

        var safeCmd = string.IsNullOrWhiteSpace(commandName) ? "REDIS" : commandName.Trim().ToUpperInvariant();
        var safeKey = _options.CaptureKeyNames && !string.IsNullOrEmpty(key)
            ? RuntimeHelper.Truncate(coreEngine != null ? coreEngine.Masker.MaskText(key) : key, _options.MaxKeyLength)
            : string.Empty;

        using var suppress = RuntimeLensActivityContext.SuppressRedisDiagnosticListener();
        using var scope = _engine.StartScope($"REDIS {safeCmd}", category: "REDIS");

        scope.AddTag("redis.command", safeCmd);
        scope.AddTag("dependency.type", "REDIS");
        if (!string.IsNullOrEmpty(safeKey)) scope.AddTag("redis.key", safeKey);
        if (!string.IsNullOrEmpty(_safeEndpoint)) scope.AddTag("redis.endpoint", _safeEndpoint);

        var startTs = RuntimeHelper.GetTimestamp();
        Exception? capturedEx = null;

        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            capturedEx = ex;
            scope.TrackException(ex);
            throw;
        }
        finally
        {
            var elapsedMs = RuntimeHelper.GetElapsedMilliseconds(startTs);
            var isTimeout = capturedEx is RedisTimeoutException or TimeoutException;

            if (elapsedMs >= _options.SlowCommandThresholdMs)
            {
                scope.AddTag("redis.slow", "true");
            }

            if (scope is RuntimeLensScope rlScope)
            {
                rlScope.SetExplicitDuration(elapsedMs);
                rlScope.SetRedisDetails(new RedisDiagnosticInfo
                {
                    Command = safeCmd,
                    Key = safeKey,
                    Endpoint = _safeEndpoint,
                    DurationMs = elapsedMs,
                    IsSuccess = capturedEx is null,
                    IsTimeout = isTimeout,
                    ErrorMessage = capturedEx?.Message ?? string.Empty
                });
            }

            _engine.Metrics.Counter("redis.commands", "count").Increment(1.0, new KeyValuePair<string, string>("command", safeCmd));
            _engine.Metrics.Histogram("redis.duration", "ms").Record(Math.Round(elapsedMs, 2), new KeyValuePair<string, string>("command", safeCmd));
        }
    }

    /// <summary>
    /// Extracts host:port only — never logs connection strings, usernames, or passwords.
    /// </summary>
    public static string ExtractSafeEndpoint(IConnectionMultiplexer? multiplexer)
    {
        if (multiplexer is null) return string.Empty;
        try
        {
            var endpoints = multiplexer.GetEndPoints(configuredOnly: true);
            if (endpoints.Length == 0) return string.Empty;

            return endpoints[0] switch
            {
                DnsEndPoint dns => $"{dns.Host}:{dns.Port}",
                IPEndPoint ip => $"{ip.Address}:{ip.Port}",
                _ => endpoints[0].ToString() ?? string.Empty
            };
        }
        catch
        {
            return string.Empty;
        }
    }
}

public static class RuntimeLensRedisExtensions
{
    public static IServiceCollection AddRuntimeLensRedis(
        this IServiceCollection services,
        Action<RedisInstrumentationOptions>? configure = null)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));
        var opts = new RedisInstrumentationOptions();
        configure?.Invoke(opts);

        services.Configure<RedisInstrumentationOptions>(o =>
        {
            o.SlowCommandThresholdMs = opts.SlowCommandThresholdMs;
            o.CaptureKeyNames = opts.CaptureKeyNames;
            o.MaxKeyLength = opts.MaxKeyLength;
        });

        services.TryAddSingleton(sp =>
        {
            var mux = sp.GetRequiredService<IConnectionMultiplexer>();
            var lens = sp.GetRequiredService<IRuntimeLens>();
            var resolved = sp.GetService<IOptions<RedisInstrumentationOptions>>()?.Value ?? opts;
            return new RuntimeLensRedisClient(mux.GetDatabase(), lens, resolved);
        });

        return services;
    }

    public static RuntimeLensRedisClient WithRuntimeLens(this IDatabase database, IRuntimeLens runtimeLens, RedisInstrumentationOptions? options = null)
        => new(database, runtimeLens, options);
}
