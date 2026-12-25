# RuntimeLens.Integrations.Kafka

**Kafka messages in the traces and on the topology map of [RuntimeLens](https://github.com/erbasaran/RuntimeLens.NET), for `Confluent.Kafka`.**

`Confluent.Kafka` publishes no diagnostics of its own. This package wraps its producers and consumers: each message gets a span, and the consumer continues the trace of the producer, also across services. Clients such as RabbitMQ, MassTransit, or KafkaFlow need no package because RuntimeLens records them automatically.

## Installation

```bash
dotnet add package RuntimeLens.Integrations.Kafka
```

**Target frameworks:** `netstandard2.0`, `net8.0`, `net9.0`, `net10.0`, `net11.0`

## Producer

```csharp
using Confluent.Kafka;
using RuntimeLens.Abstractions;
using RuntimeLens.Integrations.Kafka;

var config = new ProducerConfig { BootstrapServers = "kafka:9092" };

builder.Services.AddSingleton(sp =>
    new ProducerBuilder<string, string>(config).BuildWithRuntimeLens(sp.GetRequiredService<IRuntimeLens>(), config));
```

## Consumer

```csharp
var config = new ConsumerConfig { BootstrapServers = "kafka:9092", GroupId = "billing" };
using var consumer = new ConsumerBuilder<string, string>(config).BuildWithRuntimeLens(runtimeLens, config);
consumer.Subscribe("orders");

while (!stoppingToken.IsCancellationRequested)
{
    var message = consumer.Consume(stoppingToken);
    await HandleAsync(message); // queries, HTTP calls, and logs of the handler become part of the trace
}
```

The span of a message lasts until the next call to `Consume`, `Commit`, `Close`, or `Dispose`.

Clients that already exist are wrapped with `producer.WithRuntimeLens(runtimeLens, options)` and `consumer.WithRuntimeLens(runtimeLens, options)`.

## Options (`KafkaInstrumentationOptions`)

| Option | Default | Description |
|---|---|---|
| `BootstrapServers` | from the client configuration | Broker address shown on the topology map |
| `ConsumerGroup` | from the client configuration | Consumer group shown on consumed messages |
| `PropagateTraceContext` | `true` | Adds W3C `traceparent` headers to produced messages |

Message contents are never recorded.

## Documentation

- [Configuration reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md#automatic-instrumentation)
- [GitHub repository](https://github.com/erbasaran/RuntimeLens.NET)
