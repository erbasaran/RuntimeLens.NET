using Confluent.Kafka;
using RuntimeLens.Abstractions;

namespace RuntimeLens.Integrations.Kafka;

/// <summary>
/// Options controlling Kafka telemetry.
/// </summary>
public sealed class KafkaInstrumentationOptions
{
    /// <summary>
    /// Broker address shown on the topology map. The builder extensions fill it from <c>bootstrap.servers</c>.
    /// </summary>
    public string BootstrapServers { get; set; } = string.Empty;

    /// <summary>
    /// Consumer group shown on consumed messages. The builder extensions fill it from <c>group.id</c>.
    /// </summary>
    public string ConsumerGroup { get; set; } = string.Empty;

    /// <summary>
    /// Adds W3C <c>traceparent</c> headers to produced messages so that consumers join the trace. Default: true.
    /// </summary>
    public bool PropagateTraceContext { get; set; } = true;
}

public static class RuntimeLensKafkaExtensions
{
    /// <summary>Records every message sent through the producer.</summary>
    public static IProducer<TKey, TValue> WithRuntimeLens<TKey, TValue>(this IProducer<TKey, TValue> producer, IRuntimeLens runtimeLens, KafkaInstrumentationOptions? options = null)
    {
        if (producer is null) throw new ArgumentNullException(nameof(producer));
        if (runtimeLens is null) throw new ArgumentNullException(nameof(runtimeLens));
        return producer is InstrumentedProducer<TKey, TValue> || runtimeLens is not RuntimeLensEngine engine
            ? producer
            : new InstrumentedProducer<TKey, TValue>(producer, engine, options ?? new KafkaInstrumentationOptions());
    }

    /// <summary>
    /// Records every consumed message. The span of a message covers the time from <c>Consume</c> until the next call to
    /// <c>Consume</c>, <c>Commit</c>, <c>Close</c>, or <c>Dispose</c>, so everything the handler does is part of the trace.
    /// </summary>
    public static IConsumer<TKey, TValue> WithRuntimeLens<TKey, TValue>(this IConsumer<TKey, TValue> consumer, IRuntimeLens runtimeLens, KafkaInstrumentationOptions? options = null)
    {
        if (consumer is null) throw new ArgumentNullException(nameof(consumer));
        if (runtimeLens is null) throw new ArgumentNullException(nameof(runtimeLens));
        return consumer is InstrumentedConsumer<TKey, TValue> || runtimeLens is not RuntimeLensEngine engine
            ? consumer
            : new InstrumentedConsumer<TKey, TValue>(consumer, engine, options ?? new KafkaInstrumentationOptions());
    }

    /// <summary>Builds a producer from <paramref name="config"/> and records its messages.</summary>
    public static IProducer<TKey, TValue> BuildWithRuntimeLens<TKey, TValue>(this ProducerBuilder<TKey, TValue> builder, IRuntimeLens runtimeLens, ClientConfig config)
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        return builder.Build().WithRuntimeLens(runtimeLens, FromConfig(config));
    }

    /// <summary>Builds a consumer from <paramref name="config"/> and records its messages.</summary>
    public static IConsumer<TKey, TValue> BuildWithRuntimeLens<TKey, TValue>(this ConsumerBuilder<TKey, TValue> builder, IRuntimeLens runtimeLens, ClientConfig config)
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        return builder.Build().WithRuntimeLens(runtimeLens, FromConfig(config));
    }

    private static KafkaInstrumentationOptions FromConfig(ClientConfig config)
    {
        if (config is null) throw new ArgumentNullException(nameof(config));
        return new KafkaInstrumentationOptions
        {
            BootstrapServers = config.BootstrapServers ?? string.Empty,
            ConsumerGroup = (config as ConsumerConfig)?.GroupId ?? string.Empty
        };
    }
}
