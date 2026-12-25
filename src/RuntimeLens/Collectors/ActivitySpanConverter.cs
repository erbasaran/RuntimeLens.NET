using System.Diagnostics;
using System.Globalization;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using RuntimeLens.Options;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens.Collectors;

/// <summary>
/// Converts completed activities into RuntimeLens spans using OpenTelemetry semantic conventions (current and legacy
/// attribute names). Shared by the built-in activity listener and the OpenTelemetry bridge.
/// </summary>
internal sealed class ActivitySpanConverter
{
    private readonly RuntimeLensEngine _engine;
    private readonly RuntimeLensOptions _options;

    public ActivitySpanConverter(RuntimeLensEngine engine)
    {
        _engine = engine;
        _options = engine.Options;
    }

    public void Capture(Activity activity)
    {
        var tags = new TagReader(activity);
        var databaseSystem = tags.First("db.system.name", "db.system");
        var messagingSystem = tags.First("messaging.system");
        var rpcSystem = tags.First("rpc.system.name", "rpc.system");
        var source = activity.Source.Name;

        if (databaseSystem is null && messagingSystem is null && rpcSystem is null)
        {
            // Libraries without semantic conventions are recognized by their source name.
            if (source == "Npgsql") databaseSystem = "postgresql";
            else if (source is "MySqlConnector" or "connector-net") databaseSystem = "mysql";
            else if (source.StartsWith("Oracle.", StringComparison.Ordinal)) databaseSystem = "oracle";
            else if (source.StartsWith("Elastic.", StringComparison.Ordinal)) databaseSystem = "elasticsearch";
            else if (source.StartsWith("MongoDB.", StringComparison.Ordinal)) databaseSystem = "mongodb";
            else if (source.StartsWith("RabbitMQ.", StringComparison.Ordinal)) messagingSystem = "rabbitmq";
            else if (source.IndexOf("Kafka", StringComparison.OrdinalIgnoreCase) >= 0) messagingSystem = "kafka";
            else if (source.StartsWith("Grpc.", StringComparison.Ordinal)) rpcSystem = "grpc";
        }

        if (databaseSystem != null) CaptureDatabase(activity, ref tags, NormalizeSystem(databaseSystem));
        else if (messagingSystem != null) CaptureMessaging(activity, ref tags, NormalizeSystem(messagingSystem));
        else if (rpcSystem != null) CaptureRpc(activity, ref tags, NormalizeSystem(rpcSystem));
        else CaptureGeneric(activity);
    }

    private void CaptureDatabase(Activity activity, ref TagReader tags, string system)
    {
        var isSearch = system is "elasticsearch" or "opensearch";
        var isRelational = IsRelational(system);
        if (isRelational ? !_options.EnableSqlTracking || RuntimeLensActivityContext.IsSqlSuppressed || ActivityMarkers.IsCoveredByOrm(activity) : system == "redis" && !_options.EnableRedisTracking) return;

        var durationMs = activity.Duration.TotalMilliseconds;
        var target = GetServer(ref tags);
        var statement = tags.First("db.query.text", "db.statement") ?? string.Empty;
        var database = tags.First("db.namespace", "db.name") ?? string.Empty;
        var exception = GetException(activity);

        if (isRelational)
        {
            // Connection open and other bookkeeping activities have no statement and would only add noise.
            if (statement.Length == 0 && tags.First("db.operation.name", "db.operation", "db.stored_procedure.name") is null && exception is null) return;

            DiagnosticSourceListener.CaptureSql(_engine, new SqlDiagnosticInfo
            {
                CommandText = statement.Length > 0 ? statement : tags.First("db.stored_procedure.name", "db.operation.name", "db.operation") ?? activity.DisplayName,
                Database = StripInstance(database),
                DataSource = target.Length > 0 ? target : tags.First("db.connection_id") ?? string.Empty,
                Provider = system,
                DurationMs = durationMs,
                IsSuccess = exception is null,
                ErrorMessage = exception?.Message ?? string.Empty
            }, activity.StartTimeUtc, exception?.ToException(), activity);
            return;
        }

        var collection = tags.First("db.collection.name", "db.mongodb.collection", "db.elasticsearch.path_parts.index") ?? string.Empty;
        var operation = tags.First("db.operation.name", "db.operation") ?? activity.DisplayName;
        var span = CreateSpan(activity, isSearch ? TelemetryCategories.Search : TelemetryCategories.NoSql, TelemetrySpanKind.Client, exception);
        span.OperationName = Join(GetDisplayName(system), operation, collection);
        span.Dependency = new DependencyInfo
        {
            Type = isSearch ? DependencyTypes.Search : system == "redis" ? DependencyTypes.Cache : DependencyTypes.Database,
            System = system,
            Target = target,
            Name = database.Length > 0 ? StripInstance(database) : isSearch ? collection : string.Empty,
            Operation = Join(operation, collection)
        };
        if (int.TryParse(tags.First("http.response.status_code", "db.response.status_code"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var status) && status is >= 100 and < 600)
        {
            span.HttpStatusCode = status;
        }
        CopyTags(activity, span);
        _engine.CaptureDependency(span, activity);
    }

    private void CaptureMessaging(Activity activity, ref TagReader tags, string system)
    {
        if (!_options.EnableMessagingTracking) return;

        var kind = activity.Kind switch
        {
            ActivityKind.Producer => TelemetrySpanKind.Producer,
            ActivityKind.Consumer => TelemetrySpanKind.Consumer,
            ActivityKind.Client => TelemetrySpanKind.Client,
            _ => TelemetrySpanKind.Internal
        };
        var operation = tags.First("messaging.operation.type", "messaging.operation.name", "messaging.operation") ?? (kind == TelemetrySpanKind.Consumer ? "process" : "publish");
        var destination = tags.First("messaging.destination.name", "messaging.destination", "messaging.source.name") ?? string.Empty;
        var routingKey = tags.First("messaging.rabbitmq.destination.routing_key", "messaging.rabbitmq.routing_key", "messaging.kafka.message.key") ?? string.Empty;
        var exception = GetException(activity);

        // The default RabbitMQ exchange routes by queue name, which is the more meaningful destination.
        if ((destination.Length == 0 || destination == "amq.default") && routingKey.Length > 0) destination = routingKey;

        // Polling clients report empty receives as consumer activities; only operations that carry a message are entry points.
        var span = CreateSpan(activity, TelemetryCategories.Messaging, kind, exception);
        span.OperationName = Join(GetDisplayName(system), operation, destination);
        span.MessagingDetails = new MessagingDiagnosticInfo
        {
            System = system,
            Operation = operation,
            Destination = destination,
            RoutingKey = routingKey,
            ConsumerGroup = tags.First("messaging.consumer.group.name", "messaging.kafka.consumer.group") ?? string.Empty,
            MessageId = tags.First("messaging.message.id", "messaging.message_id") ?? string.Empty,
            Partition = tags.First("messaging.destination.partition.id", "messaging.kafka.destination.partition", "messaging.kafka.partition") ?? string.Empty,
            Offset = tags.First("messaging.kafka.message.offset", "messaging.kafka.offset") ?? string.Empty,
            BodySizeBytes = long.TryParse(tags.First("messaging.message.body.size", "messaging.message_payload_size_bytes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ? size : null,
            Server = GetServer(ref tags),
            DurationMs = span.DurationMs,
            IsSuccess = exception is null,
            ErrorMessage = exception?.Message ?? string.Empty
        };
        _engine.CaptureDependency(span, activity);
    }

    private void CaptureRpc(Activity activity, ref TagReader tags, string system)
    {
        var kind = activity.Kind == ActivityKind.Server ? TelemetrySpanKind.Server : TelemetrySpanKind.Client;
        if (kind == TelemetrySpanKind.Server) return; // Inbound gRPC is already recorded by the HTTP middleware.

        var method = Join("/", tags.First("rpc.service"), tags.First("rpc.method"));
        if (method.Length == 0) method = tags.First("grpc.method") ?? activity.DisplayName;

        var span = CreateSpan(activity, TelemetryCategories.Rpc, kind, GetException(activity));
        span.OperationName = $"{GetDisplayName(system)} {method}";
        span.Dependency = new DependencyInfo
        {
            Type = DependencyTypes.Rpc,
            System = system,
            Target = GetServer(ref tags),
            Operation = method
        };
        CopyTags(activity, span);
        _engine.CaptureDependency(span, activity);
    }

    private void CaptureGeneric(Activity activity)
    {
        var kind = activity.Kind switch
        {
            ActivityKind.Client => TelemetrySpanKind.Client,
            ActivityKind.Producer => TelemetrySpanKind.Producer,
            ActivityKind.Consumer => TelemetrySpanKind.Consumer,
            ActivityKind.Server => TelemetrySpanKind.Server,
            _ => TelemetrySpanKind.Internal
        };
        var category = string.IsNullOrWhiteSpace(activity.Source.Name) ? TelemetryCategories.Custom : activity.Source.Name;
        var span = CreateSpan(activity, category, kind, GetException(activity));
        CopyTags(activity, span);
        if (RuntimeLensActivityContext.ExtractBaggage(activity) is { } baggage) span.Baggage = baggage;
        _engine.CaptureDependency(span, activity);
    }

    private static TraceSnapshot CreateSpan(Activity activity, string category, TelemetrySpanKind kind, ActivityError? error) => new()
    {
        OperationName = activity.DisplayName,
        Category = category,
        Kind = kind,
        StartTimestampUtc = activity.StartTimeUtc,
        DurationMs = activity.Duration.TotalMilliseconds,
        Exception = error is null ? null : new DiagnosticExceptionInfo
        {
            Type = error.Type,
            Message = error.Message,
            StackTrace = error.StackTrace,
            TimestampUtc = activity.StartTimeUtc + activity.Duration
        }
    };

    private static void CopyTags(Activity activity, TraceSnapshot span)
    {
        foreach (var tag in activity.TagObjects)
        {
            if (span.Tags.Count >= 32) break;
            if (tag.Value is null) continue;
            span.Tags.Add(new DiagnosticTag(tag.Key, RuntimeHelper.Truncate(Convert.ToString(tag.Value, CultureInfo.InvariantCulture), 4096)));
        }
    }

    private static ActivityError? GetException(Activity activity)
    {
        foreach (var activityEvent in activity.Events)
        {
            if (activityEvent.Name != "exception") continue;
            string type = "Exception", message = string.Empty, stack = string.Empty;
            foreach (var tag in activityEvent.Tags)
            {
                if (tag.Key == "exception.type") type = tag.Value?.ToString() ?? type;
                else if (tag.Key == "exception.message") message = tag.Value?.ToString() ?? message;
                else if (tag.Key == "exception.stacktrace") stack = tag.Value?.ToString() ?? stack;
            }
            return new ActivityError(type, message, stack);
        }

        if (activity.Status != ActivityStatusCode.Error) return null;
        return new ActivityError(
            activity.GetTagItem("error.type")?.ToString() ?? "OperationFailed",
            string.IsNullOrEmpty(activity.StatusDescription) ? activity.DisplayName + " failed." : activity.StatusDescription!,
            string.Empty);
    }

    private static string GetServer(ref TagReader tags)
    {
        var host = tags.First("server.address", "net.peer.name", "net.peer.ip", "network.peer.address", "messaging.kafka.bootstrap.servers", "messaging.url") ?? string.Empty;
        if (host.Length == 0 && tags.First("url.full", "rpc.server") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return uri.Authority;
        }

        var port = tags.First("server.port", "net.peer.port", "network.peer.port");
        if (host.Length == 0 || string.IsNullOrEmpty(port) || port == "0" || host.IndexOf('/') >= 0) return TelemetryNormalizer.NormalizeDataSource(host);
        return host.EndsWith(":" + port, StringComparison.Ordinal) ? host : $"{host}:{port}";
    }

    /// <summary>
    /// Returns whether an activity source belongs to an ADO.NET driver that EF Core can sit on top of.
    /// </summary>
    internal static bool IsRelationalDriver(string sourceName)
        => sourceName is "Npgsql" or "MySqlConnector" or "connector-net" ||
           sourceName.StartsWith("Oracle.", StringComparison.Ordinal) ||
           sourceName.EndsWith(".SqlClient", StringComparison.Ordinal);

    private static bool IsRelational(string system)
        => system is "postgresql" or "mssql" or "oracle" or "mysql" or "mariadb" or "sqlite" or "db2" or "firebird" or "cockroachdb" or "clickhouse" or "sql";

    private static string NormalizeSystem(string system) => system.ToLowerInvariant() switch
    {
        "microsoft.sql_server" or "sqlserver" or "sql_server" => "mssql",
        "oracle.db" or "oracledb" => "oracle",
        "postgres" => "postgresql",
        "other_sql" => "sql",
        "azure.cosmosdb" or "cosmosdb" => "cosmosdb",
        "azure.servicebus" or "servicebus" => "servicebus",
        "azure.eventhubs" or "eventhubs" => "eventhubs",
        "in_memory" or "in-memory" => "inmemory",
        var value => value
    };

    internal static string GetDisplayName(string system) => system switch
    {
        "postgresql" => "PostgreSQL",
        "mssql" => "SQL Server",
        "oracle" => "Oracle",
        "mysql" => "MySQL",
        "mongodb" => "MongoDB",
        "elasticsearch" => "Elasticsearch",
        "opensearch" => "OpenSearch",
        "cassandra" => "Cassandra",
        "cosmosdb" => "Cosmos DB",
        "couchbase" => "Couchbase",
        "redis" => "Redis",
        "rabbitmq" => "RabbitMQ",
        "kafka" => "Kafka",
        "servicebus" => "Service Bus",
        "eventhubs" => "Event Hubs",
        "nats" => "NATS",
        "grpc" => "gRPC",
        _ => system
    };

    // Npgsql and SQL Server report "instance|database" or "instance.database" namespaces.
    private static string StripInstance(string database)
    {
        var separator = database.LastIndexOf('|');
        return separator >= 0 && separator < database.Length - 1 ? database.Substring(separator + 1) : database;
    }

    private static string Join(string first, string? second, string? third)
    {
        if (first == "/") return string.IsNullOrEmpty(second) ? third ?? string.Empty : string.IsNullOrEmpty(third) ? second! : $"{second}/{third}";
        var result = first;
        if (!string.IsNullOrEmpty(second)) result += " " + second;
        if (!string.IsNullOrEmpty(third)) result += " " + third;
        return result;
    }

    private static string Join(string first, string second) => second.Length == 0 ? first : first + " " + second;

    private sealed class ActivityError
    {
        public ActivityError(string type, string message, string stackTrace)
        {
            Type = type;
            Message = message;
            StackTrace = stackTrace;
        }

        public string Type { get; }
        public string Message { get; }
        public string StackTrace { get; }

        public DiagnosticExceptionInfo ToException() => new() { Type = Type, Message = Message, StackTrace = StackTrace };
    }

    private readonly struct TagReader
    {
        private readonly Activity _activity;

        public TagReader(Activity activity) => _activity = activity;

        public string? First(string a, string? b = null, string? c = null, string? d = null, string? e = null, string? f = null)
            => Read(a) ?? Read(b) ?? Read(c) ?? Read(d) ?? Read(e) ?? Read(f);

        private string? Read(string? key)
        {
            if (key is null) return null;
            var value = Convert.ToString(_activity.GetTagItem(key), CultureInfo.InvariantCulture);
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }
}
