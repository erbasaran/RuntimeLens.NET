using System.Collections.Concurrent;
using System.Net;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Tracing;
using StackExchange.Redis;
using StackExchange.Redis.Profiling;

namespace RuntimeLens.Integrations.Redis;

/// <summary>
/// Records every command that runs through a <see cref="IConnectionMultiplexer"/>, including those issued by caching and
/// locking libraries, by using the profiling API of StackExchange.Redis. Commands are collected by the client library and
/// converted in batches, so the calling code is never delayed.
/// </summary>
public sealed class RuntimeLensRedisProfiler : IDisposable
{
    private const int DrainIntervalMs = 1000;
    private const int IdleSessionLifetimeMs = 60_000;
    private const int CompletedSessionLifetimeMs = 2_000;

    private readonly RuntimeLensEngine? _engine;
    private readonly RedisInstrumentationOptions _options;
    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly ConditionalAttachments _attached = new();
    private readonly SessionEntry _ambient;
    private readonly Timer _timer;
    private int _draining;
    private volatile bool _disposed;

    public RuntimeLensRedisProfiler(IRuntimeLens engine, RedisInstrumentationOptions? options = null)
    {
        if (engine is null) throw new ArgumentNullException(nameof(engine));
        _engine = engine as RuntimeLensEngine;
        _options = options ?? new RedisInstrumentationOptions();
        _ambient = new SessionEntry(this, string.Empty, string.Empty, null);
        _timer = new Timer(static state => ((RuntimeLensRedisProfiler)state!).Flush(), this, DrainIntervalMs, DrainIntervalMs);
    }

    /// <summary>
    /// Starts recording the commands of a connection. A multiplexer supports a single profiler, therefore this replaces a
    /// profiler registered by other tooling.
    /// </summary>
    public void Attach(IConnectionMultiplexer multiplexer)
    {
        if (multiplexer is null) throw new ArgumentNullException(nameof(multiplexer));
        if (_disposed || _engine is null || !_engine.Options.EnableRedisTracking || !_attached.TryAdd(multiplexer)) return;
        multiplexer.RegisterProfiler(GetSession!);
    }

    /// <summary>
    /// Returns the profiling session of the current operation, or <c>null</c> when commands must not be recorded. Assign it to
    /// <c>RedisCacheOptions.ProfilingSession</c> to record a distributed cache that owns its connection.
    /// </summary>
    public ProfilingSession? GetSession()
    {
        if (_disposed || _engine is null || RuntimeLensActivityContext.IsRedisSuppressed || !_engine.CanCaptureDependency()) return null;

        var context = _engine.ResolveDependencyContext(TelemetrySpanKind.Client);
        if (!context.HasLocalParent) return _ambient.Session;

        if (context.Scope is { } scope && context.ParentSpanId == scope.SpanId)
        {
            return scope.GetOrAttach(owner => new SessionEntry(this, owner.TraceId, owner.SpanId, owner)).Use();
        }

        return _sessions.GetOrAdd(context.ParentSpanId, parentSpanId => new SessionEntry(this, context.TraceId, parentSpanId, context.Scope)).Use();
    }

    /// <summary>
    /// Converts the commands that completed since the last call. Runs automatically every second.
    /// </summary>
    public void Flush()
    {
        if (Interlocked.Exchange(ref _draining, 1) != 0) return;
        try
        {
            Drain(_ambient);
            var now = Environment.TickCount;
            foreach (var pair in _sessions)
            {
                var entry = pair.Value;
                if (Drain(entry) > 0) continue;

                // Commands complete within the client timeout, so an idle session does not receive late results anymore.
                if (unchecked(now - entry.LastUsed) > (entry.IsCompleted ? CompletedSessionLifetimeMs : IdleSessionLifetimeMs))
                {
                    entry.IsTracked = false;
                    _sessions.TryRemove(pair.Key, out _);
                }
            }
        }
        catch
        {
            // Never affect the application
        }
        finally
        {
            Volatile.Write(ref _draining, 0);
        }
    }

    private int Drain(SessionEntry entry)
    {
        var count = 0;
        foreach (var command in entry.Session.FinishProfiling())
        {
            count++;
            try { Record(command, entry); } catch { }
        }
        return count;
    }

    private void Record(IProfiledCommand command, SessionEntry entry)
    {
        var name = command.Command ?? "REDIS";
        // The connection keeps itself alive outside of any request; those commands are not application traffic.
        if (entry.IsAmbient && IsConnectionMaintenance(name)) return;

        var durationMs = Math.Max(0.0, command.ElapsedTime.TotalMilliseconds);
        var span = new TraceSnapshot
        {
            OperationName = "REDIS " + name,
            Category = TelemetryCategories.Redis,
            Kind = TelemetrySpanKind.Client,
            StartTimestampUtc = DateTime.SpecifyKind(command.CommandCreated, DateTimeKind.Utc),
            DurationMs = durationMs,
            RedisDetails = new RedisDiagnosticInfo
            {
                Command = name,
                Endpoint = FormatEndpoint(command.EndPoint),
                DurationMs = durationMs,
                IsSuccess = true
            }
        };

        if (command.Db >= 0) span.Tags.Add(new DiagnosticTag("db.namespace", command.Db.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (durationMs >= _options.SlowCommandThresholdMs) span.Tags.Add(new DiagnosticTag("redis.slow", "true"));
        if (command.RetransmissionReason is { } reason) span.Tags.Add(new DiagnosticTag("redis.retransmission", reason.ToString()));

        var context = entry.IsAmbient
            ? new DependencyContext(RuntimeLensActivityContext.NewTraceId(), string.Empty, string.Empty, null, hasLocalParent: false)
            : new DependencyContext(entry.TraceId, string.Empty, entry.ParentSpanId, entry.Scope, hasLocalParent: true);
        _engine!.CaptureDependency(span, context);
        RedisTelemetry.RecordMetrics(_engine, name, durationMs);
    }

    internal static string FormatEndpoint(EndPoint? endpoint) => endpoint switch
    {
        null => string.Empty,
        DnsEndPoint dns => $"{dns.Host}:{dns.Port}",
        IPEndPoint ip => ip.ToString(),
        _ => endpoint.ToString() ?? string.Empty
    };

    private static bool IsConnectionMaintenance(string command) => command.ToUpperInvariant() is
        "PING" or "ECHO" or "INFO" or "CONFIG" or "CLIENT" or "CLUSTER" or "HELLO" or "AUTH" or "SELECT" or "SENTINEL" or
        "READONLY" or "ROLE" or "TIME" or "SUBSCRIBE" or "UNSUBSCRIBE" or "PSUBSCRIBE" or "PUNSUBSCRIBE" or "ASKING" or "QUIT";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        Flush();
        _sessions.Clear();
    }

    /// <summary>
    /// Commands issued below one parent span.
    /// </summary>
    private sealed class SessionEntry : IScopeAttachment
    {
        private readonly RuntimeLensRedisProfiler _owner;
        private volatile RuntimeLensScope? _scope;
        private volatile bool _isTracked;
        private volatile bool _isCompleted;
        private volatile int _lastUsed = Environment.TickCount;

        public SessionEntry(RuntimeLensRedisProfiler owner, string traceId, string parentSpanId, RuntimeLensScope? scope)
        {
            _owner = owner;
            _scope = scope;
            TraceId = traceId;
            ParentSpanId = parentSpanId;
        }

        public ProfilingSession Session { get; } = new();
        public string TraceId { get; }
        public string ParentSpanId { get; }
        public RuntimeLensScope? Scope => _scope;
        public bool IsAmbient => ParentSpanId.Length == 0;
        public bool IsCompleted => _isCompleted;
        public int LastUsed => _lastUsed;
        public bool IsTracked { set => _isTracked = value; }

        public ProfilingSession Use()
        {
            _lastUsed = Environment.TickCount;
            if (!_isTracked)
            {
                _isTracked = true;
                _owner._sessions[ParentSpanId] = this;
            }
            return Session;
        }

        // Completed commands join the call tree of the request. Later ones are picked up by the timer, for which the
        // identifiers are sufficient; releasing the scope keeps finished requests from staying in memory.
        public void OnScopeCompleting()
        {
            _owner.Drain(this);
            _lastUsed = Environment.TickCount;
            _isCompleted = true;
            _scope = null;
        }
    }

    /// <summary>
    /// Remembers attached connections without keeping them alive.
    /// </summary>
    private sealed class ConditionalAttachments
    {
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IConnectionMultiplexer, object> _items = new();

        public bool TryAdd(IConnectionMultiplexer multiplexer)
        {
            lock (_items)
            {
                if (_items.TryGetValue(multiplexer, out _)) return false;
                _items.Add(multiplexer, this);
                return true;
            }
        }
    }
}

internal static class RedisTelemetry
{
    public static void RecordMetrics(IRuntimeLens engine, string command, double durationMs)
    {
        var tag = new KeyValuePair<string, string>("command", command);
        engine.Metrics.Counter("redis.commands", "count").Increment(1.0, tag);
        engine.Metrics.Histogram("redis.duration", "ms").Record(Math.Round(durationMs, 3), tag);
    }
}
