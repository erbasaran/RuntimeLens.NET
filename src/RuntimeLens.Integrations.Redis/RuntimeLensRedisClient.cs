using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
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

        if (_engine is not RuntimeLensEngine core || !core.Options.EnableRedisTracking || !core.CanCaptureDependency())
        {
            return await operation().ConfigureAwait(false);
        }

        var command = string.IsNullOrWhiteSpace(commandName) ? "REDIS" : commandName.Trim().ToUpperInvariant();
        var context = core.ResolveDependencyContext(TelemetrySpanKind.Client);
        var startUtc = DateTime.UtcNow;
        var startTimestamp = RuntimeHelper.GetTimestamp();
        Exception? exception = null;

        // The profiler would report the same command without its key and outcome.
        using var suppress = RuntimeLensActivityContext.SuppressRedisDiagnosticListener();
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            exception = ex;
            throw;
        }
        finally
        {
            Record(core, context, command, key, startUtc, RuntimeHelper.GetElapsedMilliseconds(startTimestamp), exception);
        }
    }

    private void Record(RuntimeLensEngine core, DependencyContext context, string command, string? key, DateTime startUtc, double durationMs, Exception? exception)
    {
        try
        {
            // Values are masked on the telemetry worker. The key keeps extra length so that masking sees secrets at the cut.
            var span = new TraceSnapshot
            {
                OperationName = "REDIS " + command,
                Category = TelemetryCategories.Redis,
                Kind = TelemetrySpanKind.Client,
                StartTimestampUtc = startUtc,
                DurationMs = durationMs,
                Exception = exception != null ? DiagnosticExceptionInfo.FromException(exception) : null,
                RedisDetails = new RedisDiagnosticInfo
                {
                    Command = command,
                    Key = _options.CaptureKeyNames && !string.IsNullOrEmpty(key) ? RuntimeHelper.Truncate(core.Masker.MaskText(key!), _options.MaxKeyLength) : string.Empty,
                    Endpoint = _safeEndpoint,
                    DurationMs = durationMs,
                    IsSuccess = exception is null,
                    IsTimeout = exception is TimeoutException,
                    ErrorMessage = exception?.Message ?? string.Empty
                }
            };
            if (durationMs >= _options.SlowCommandThresholdMs) span.Tags.Add(new DiagnosticTag("redis.slow", "true"));

            core.CaptureDependency(span, context);
            RedisTelemetry.RecordMetrics(core, command, durationMs);
        }
        catch
        {
            // Never affect the application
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

            return RuntimeLensRedisProfiler.FormatEndpoint(endpoints[0]);
        }
        catch
        {
            return string.Empty;
        }
    }
}

public static class RuntimeLensRedisExtensions
{
    /// <summary>
    /// Records every command of the registered <see cref="IConnectionMultiplexer"/> services (keyed registrations included)
    /// and registers <see cref="RuntimeLensRedisClient"/>. The order relative to the connection registration does not matter.
    /// </summary>
    public static IServiceCollection AddRuntimeLensRedis(
        this IServiceCollection services,
        Action<RedisInstrumentationOptions>? configure = null)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));

        var options = services.AddOptions<RedisInstrumentationOptions>();
        if (configure != null) options.Configure(configure);

        services.TryAddSingleton(sp => new RuntimeLensRedisProfiler(sp.GetRequiredService<IRuntimeLens>(), sp.GetRequiredService<IOptions<RedisInstrumentationOptions>>().Value));
        services.TryAddSingleton(sp => new RuntimeLensRedisClient(
            sp.GetRequiredService<IConnectionMultiplexer>().GetDatabase(),
            sp.GetRequiredService<IRuntimeLens>(),
            sp.GetRequiredService<IOptions<RedisInstrumentationOptions>>().Value));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RedisProfilerActivator>(sp =>
            new RedisProfilerActivator(sp, services, sp.GetRequiredService<RuntimeLensRedisProfiler>())));
        return services;
    }

    public static RuntimeLensRedisClient WithRuntimeLens(this IDatabase database, IRuntimeLens runtimeLens, RedisInstrumentationOptions? options = null)
        => new(database, runtimeLens, options);
}

/// <summary>
/// Attaches the profiler to registered connections once the host starts. Connections are resolved in the background so that an
/// unreachable Redis server never delays or prevents application startup.
/// </summary>
internal sealed class RedisProfilerActivator : IHostedService
{
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(1);

    private readonly IServiceProvider _provider;
    private readonly IServiceCollection _services;
    private readonly RuntimeLensRedisProfiler _profiler;
    private readonly CancellationTokenSource _stopping = new();

    public RedisProfilerActivator(IServiceProvider provider, IServiceCollection services, RuntimeLensRedisProfiler profiler)
    {
        _provider = provider;
        _services = services;
        _profiler = profiler;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var descriptor in _services.Where(static d => d.ServiceType == typeof(IConnectionMultiplexer) || d.ServiceType == typeof(ConnectionMultiplexer)).ToArray())
        {
            var instance = descriptor.IsKeyedService ? descriptor.KeyedImplementationInstance : descriptor.ImplementationInstance;
            if (instance is IConnectionMultiplexer multiplexer) _profiler.Attach(multiplexer);
            else if (descriptor.Lifetime == ServiceLifetime.Singleton) _ = Task.Run(() => AttachAsync(descriptor), CancellationToken.None);
        }
        return Task.CompletedTask;
    }

    private async Task AttachAsync(ServiceDescriptor descriptor)
    {
        var delay = TimeSpan.FromSeconds(2);
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                var service = descriptor.IsKeyedService
                    ? (_provider as IKeyedServiceProvider)?.GetKeyedService(descriptor.ServiceType, descriptor.ServiceKey)
                    : _provider.GetService(descriptor.ServiceType);
                if (service is IConnectionMultiplexer multiplexer) _profiler.Attach(multiplexer);
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch
            {
                // The server is not reachable yet
            }

            try { await Task.Delay(delay, _stopping.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            delay = delay + delay > MaxRetryDelay ? MaxRetryDelay : delay + delay;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        return Task.CompletedTask;
    }
}
