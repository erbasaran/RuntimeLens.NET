namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Role of a span within a distributed trace.
/// </summary>
public enum TelemetrySpanKind
{
    Internal = 0,
    Server = 1,
    Client = 2,
    Producer = 3,
    Consumer = 4
}

/// <summary>
/// Built-in span categories emitted by RuntimeLens collectors and integrations.
/// </summary>
public static class TelemetryCategories
{
    /// <summary>Inbound HTTP requests.</summary>
    public const string Http = "HTTP";

    /// <summary>Outbound HTTP requests sent through <c>HttpClient</c>.</summary>
    public const string HttpClient = "HttpClient";

    /// <summary>Relational database commands.</summary>
    public const string Sql = "SQL";

    /// <summary>Redis commands.</summary>
    public const string Redis = "REDIS";

    /// <summary>Message broker operations (RabbitMQ, Kafka, Azure Service Bus, ...).</summary>
    public const string Messaging = "Messaging";

    /// <summary>Search engine operations (Elasticsearch, OpenSearch).</summary>
    public const string Search = "Search";

    /// <summary>Document and wide-column databases (MongoDB, Cassandra, Cosmos DB, ...).</summary>
    public const string NoSql = "NoSQL";

    /// <summary>Outbound gRPC and other RPC calls.</summary>
    public const string Rpc = "RPC";

    /// <summary>Operations profiled with <c>[ProfileMethod]</c>.</summary>
    public const string Method = "Method";

    /// <summary>User-defined scopes without an explicit category.</summary>
    public const string Custom = "Custom";
}

/// <summary>
/// Component families shown on the topology map.
/// </summary>
public static class DependencyTypes
{
    public const string Database = "database";
    public const string Cache = "cache";
    public const string Messaging = "messaging";
    public const string Search = "search";
    public const string Http = "http";
    public const string Rpc = "rpc";
    public const string Other = "other";
}

/// <summary>
/// Normalized identity of a remote component a service depends on.
/// </summary>
public sealed class DependencyInfo
{
    /// <summary>Component family. See <see cref="DependencyTypes"/>.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Product identifier such as <c>postgresql</c>, <c>mssql</c>, <c>oracle</c>, <c>redis</c>, <c>rabbitmq</c>, <c>kafka</c>, or <c>http</c>.</summary>
    public string System { get; set; } = string.Empty;

    /// <summary>Network address (<c>host[:port]</c>) or data source of the component.</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>Logical resource within the component: database, index, queue, or topic.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Low-cardinality operation such as <c>SELECT orders</c>, <c>GET</c>, or <c>publish</c>.</summary>
    public string Operation { get; set; } = string.Empty;
}

/// <summary>
/// Message broker details captured for produce, publish, receive, and process operations.
/// </summary>
public sealed class MessagingDiagnosticInfo
{
    public string System { get; set; } = string.Empty;

    /// <summary><c>publish</c>, <c>receive</c>, <c>process</c>, or a broker specific operation.</summary>
    public string Operation { get; set; } = string.Empty;

    /// <summary>Queue, topic, or exchange name.</summary>
    public string Destination { get; set; } = string.Empty;
    public string RoutingKey { get; set; } = string.Empty;
    public string ConsumerGroup { get; set; } = string.Empty;
    public string MessageId { get; set; } = string.Empty;
    public string Partition { get; set; } = string.Empty;
    public string Offset { get; set; } = string.Empty;
    public long? BodySizeBytes { get; set; }
    public string Server { get; set; } = string.Empty;
    public double DurationMs { get; set; }
    public bool IsSuccess { get; set; } = true;
    public string ErrorMessage { get; set; } = string.Empty;
}
