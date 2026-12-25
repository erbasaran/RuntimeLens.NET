using System.Globalization;
using System.Text;
using Confluent.Kafka;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Integrations.Kafka;

internal sealed class InstrumentedConsumer<TKey, TValue> : IConsumer<TKey, TValue>
{
    private readonly IConsumer<TKey, TValue> _inner;
    private readonly RuntimeLensEngine _engine;
    private readonly KafkaInstrumentationOptions _options;
    private ISpanScope? _current;

    public InstrumentedConsumer(IConsumer<TKey, TValue> inner, RuntimeLensEngine engine, KafkaInstrumentationOptions options)
    {
        _inner = inner;
        _engine = engine;
        _options = options;
    }

    public ConsumeResult<TKey, TValue> Consume(int millisecondsTimeout)
    {
        CompleteCurrent();
        return Begin(_inner.Consume(millisecondsTimeout));
    }

    public ConsumeResult<TKey, TValue> Consume(CancellationToken cancellationToken = default)
    {
        CompleteCurrent();
        return Begin(_inner.Consume(cancellationToken));
    }

    public ConsumeResult<TKey, TValue> Consume(TimeSpan timeout)
    {
        CompleteCurrent();
        return Begin(_inner.Consume(timeout));
    }

    // Consume is synchronous, so the ambient scope flows into the code that handles the returned message.
    private ConsumeResult<TKey, TValue> Begin(ConsumeResult<TKey, TValue> result)
    {
        if (result?.Message is null || result.IsPartitionEOF) return result!;

        try
        {
            _current = _engine.StartConsumerScope("Kafka process " + result.Topic, new MessagingDiagnosticInfo
            {
                System = KafkaTelemetry.System,
                Operation = "process",
                Destination = result.Topic,
                RoutingKey = KafkaTelemetry.FormatKey(result.Message.Key),
                ConsumerGroup = _options.ConsumerGroup,
                Partition = result.Partition.Value.ToString(CultureInfo.InvariantCulture),
                Offset = result.Offset.Value.ToString(CultureInfo.InvariantCulture),
                BodySizeBytes = KafkaTelemetry.GetSize(result.Message.Value),
                Server = _options.BootstrapServers
            }, ReadHeader(result.Message.Headers, KafkaTelemetry.TraceParentHeader), ReadHeader(result.Message.Headers, KafkaTelemetry.TraceStateHeader));
        }
        catch
        {
            _current = null;
        }
        return result;
    }

    private void CompleteCurrent()
    {
        var current = _current;
        _current = null;
        try { current?.Dispose(); } catch { }
    }

    private static string? ReadHeader(Headers? headers, string name)
        => headers != null && headers.TryGetLastBytes(name, out var value) && value is { Length: > 0 and <= 512 } ? Encoding.ASCII.GetString(value) : null;

    public Handle Handle => _inner.Handle;
    public string Name => _inner.Name;
    public string MemberId => _inner.MemberId;
    public List<TopicPartition> Assignment => _inner.Assignment;
    public List<string> Subscription => _inner.Subscription;
    public IConsumerGroupMetadata ConsumerGroupMetadata => _inner.ConsumerGroupMetadata;
    public int AddBrokers(string brokers) => _inner.AddBrokers(brokers);
    public void SetSaslCredentials(string username, string password) => _inner.SetSaslCredentials(username, password);
    public void Subscribe(IEnumerable<string> topics) => _inner.Subscribe(topics);
    public void Subscribe(string topic) => _inner.Subscribe(topic);
    public void Unsubscribe() => _inner.Unsubscribe();
    public void Assign(TopicPartition partition) => _inner.Assign(partition);
    public void Assign(TopicPartitionOffset partition) => _inner.Assign(partition);
    public void Assign(IEnumerable<TopicPartitionOffset> partitions) => _inner.Assign(partitions);
    public void Assign(IEnumerable<TopicPartition> partitions) => _inner.Assign(partitions);
    public void IncrementalAssign(IEnumerable<TopicPartitionOffset> partitions) => _inner.IncrementalAssign(partitions);
    public void IncrementalAssign(IEnumerable<TopicPartition> partitions) => _inner.IncrementalAssign(partitions);
    public void IncrementalUnassign(IEnumerable<TopicPartition> partitions) => _inner.IncrementalUnassign(partitions);
    public void Unassign() => _inner.Unassign();
    public void StoreOffset(ConsumeResult<TKey, TValue> result) => _inner.StoreOffset(result);
    public void StoreOffset(TopicPartitionOffset offset) => _inner.StoreOffset(offset);

    public List<TopicPartitionOffset> Commit()
    {
        CompleteCurrent();
        return _inner.Commit();
    }

    public void Commit(IEnumerable<TopicPartitionOffset> offsets)
    {
        CompleteCurrent();
        _inner.Commit(offsets);
    }

    public void Commit(ConsumeResult<TKey, TValue> result)
    {
        CompleteCurrent();
        _inner.Commit(result);
    }

    public void Seek(TopicPartitionOffset offset) => _inner.Seek(offset);
    public void Pause(IEnumerable<TopicPartition> partitions) => _inner.Pause(partitions);
    public void Resume(IEnumerable<TopicPartition> partitions) => _inner.Resume(partitions);
    public List<TopicPartitionOffset> Committed(TimeSpan timeout) => _inner.Committed(timeout);
    public List<TopicPartitionOffset> Committed(IEnumerable<TopicPartition> partitions, TimeSpan timeout) => _inner.Committed(partitions, timeout);
    public Offset Position(TopicPartition partition) => _inner.Position(partition);
    public List<TopicPartitionOffset> OffsetsForTimes(IEnumerable<TopicPartitionTimestamp> timestamps, TimeSpan timeout) => _inner.OffsetsForTimes(timestamps, timeout);
    public WatermarkOffsets GetWatermarkOffsets(TopicPartition partition) => _inner.GetWatermarkOffsets(partition);
    public WatermarkOffsets QueryWatermarkOffsets(TopicPartition partition, TimeSpan timeout) => _inner.QueryWatermarkOffsets(partition, timeout);

    public void Close()
    {
        CompleteCurrent();
        _inner.Close();
    }

    public void Dispose()
    {
        CompleteCurrent();
        _inner.Dispose();
    }
}
