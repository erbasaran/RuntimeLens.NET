using System.Globalization;
using System.Text;
using Confluent.Kafka;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Tracing;
using RuntimeLens.Utils;

namespace RuntimeLens.Integrations.Kafka;

internal sealed class InstrumentedProducer<TKey, TValue> : IProducer<TKey, TValue>
{
    private readonly IProducer<TKey, TValue> _inner;
    private readonly RuntimeLensEngine _engine;
    private readonly KafkaInstrumentationOptions _options;
    private volatile bool _reportsDisabled;

    public InstrumentedProducer(IProducer<TKey, TValue> inner, RuntimeLensEngine engine, KafkaInstrumentationOptions options)
    {
        _inner = inner;
        _engine = engine;
        _options = options;
    }

    public Handle Handle => _inner.Handle;
    public string Name => _inner.Name;
    public int AddBrokers(string brokers) => _inner.AddBrokers(brokers);
    public void SetSaslCredentials(string username, string password) => _inner.SetSaslCredentials(username, password);

    public Task<DeliveryResult<TKey, TValue>> ProduceAsync(string topic, Message<TKey, TValue> message, CancellationToken cancellationToken = default)
        => ProduceAsync(topic, null, message, cancellationToken);

    public Task<DeliveryResult<TKey, TValue>> ProduceAsync(TopicPartition topicPartition, Message<TKey, TValue> message, CancellationToken cancellationToken = default)
        => ProduceAsync(topicPartition.Topic, topicPartition, message, cancellationToken);

    private async Task<DeliveryResult<TKey, TValue>> ProduceAsync(string topic, TopicPartition? partition, Message<TKey, TValue> message, CancellationToken cancellationToken)
    {
        var send = Begin(topic, message);
        try
        {
            var result = await (partition is null
                ? _inner.ProduceAsync(topic, message, cancellationToken)
                : _inner.ProduceAsync(partition, message, cancellationToken)).ConfigureAwait(false);
            send?.Complete(result.Partition, result.Offset, null);
            return result;
        }
        catch (Exception ex)
        {
            send?.Complete(Partition.Any, Offset.Unset, ex);
            throw;
        }
    }

    public void Produce(string topic, Message<TKey, TValue> message, Action<DeliveryReport<TKey, TValue>>? deliveryHandler = null)
        => Produce(topic, null, message, deliveryHandler);

    public void Produce(TopicPartition topicPartition, Message<TKey, TValue> message, Action<DeliveryReport<TKey, TValue>>? deliveryHandler = null)
        => Produce(topicPartition.Topic, topicPartition, message, deliveryHandler);

    private void Produce(string topic, TopicPartition? partition, Message<TKey, TValue> message, Action<DeliveryReport<TKey, TValue>>? deliveryHandler)
    {
        var send = Begin(topic, message);
        try
        {
            if (send is null || (_reportsDisabled && deliveryHandler is null))
            {
                Send(deliveryHandler);
                send?.Complete(Partition.Any, Offset.Unset, null);
                return;
            }

            try
            {
                Send(report =>
                {
                    send.Complete(report.Partition, report.Offset, report.Error.IsError ? new KafkaException(report.Error) : null);
                    deliveryHandler?.Invoke(report);
                });
            }
            catch (InvalidOperationException) when (deliveryHandler is null)
            {
                // Producers with EnableDeliveryReports = false reject every handler before they accept the message. The application did
                // not pass one, so it must not notice ours. Without a report, the span ends when the message is in the local queue.
                Send(null);
                _reportsDisabled = true;
                send.Complete(Partition.Any, Offset.Unset, null);
            }
        }
        catch (Exception ex)
        {
            send?.Complete(Partition.Any, Offset.Unset, ex);
            throw;
        }

        void Send(Action<DeliveryReport<TKey, TValue>>? handler)
        {
            if (partition is null) _inner.Produce(topic, message, handler);
            else _inner.Produce(partition, message, handler);
        }
    }

    private PendingSend? Begin(string topic, Message<TKey, TValue> message)
    {
        try
        {
            if (!_engine.Options.EnableMessagingTracking || !_engine.CanCaptureDependency()) return null;

            var context = _engine.ResolveDependencyContext(TelemetrySpanKind.Producer).WithNewSpanId();
            if (_options.PropagateTraceContext && message != null)
            {
                message.Headers ??= new Headers();
                message.Headers.Remove(KafkaTelemetry.TraceParentHeader);
                message.Headers.Add(KafkaTelemetry.TraceParentHeader, Encoding.ASCII.GetBytes($"00-{context.TraceId}-{context.SpanId}-01"));
            }
            return new PendingSend(this, context, topic, message);
        }
        catch
        {
            return null;
        }
    }

    public int Poll(TimeSpan timeout) => _inner.Poll(timeout);
    public int Flush(TimeSpan timeout) => _inner.Flush(timeout);
    public void Flush(CancellationToken cancellationToken = default) => _inner.Flush(cancellationToken);
    public void InitTransactions(TimeSpan timeout) => _inner.InitTransactions(timeout);
    public void BeginTransaction() => _inner.BeginTransaction();
    public void CommitTransaction(TimeSpan timeout) => _inner.CommitTransaction(timeout);
    public void CommitTransaction() => _inner.CommitTransaction();
    public void AbortTransaction(TimeSpan timeout) => _inner.AbortTransaction(timeout);
    public void AbortTransaction() => _inner.AbortTransaction();
    public void SendOffsetsToTransaction(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout) => _inner.SendOffsetsToTransaction(offsets, groupMetadata, timeout);
    public void Dispose() => _inner.Dispose();

    private sealed class PendingSend
    {
        private readonly InstrumentedProducer<TKey, TValue> _owner;
        private readonly DependencyContext _context;
        private readonly string _topic;
        private readonly string _key;
        private readonly long? _size;
        private readonly DateTime _startUtc = DateTime.UtcNow;
        private readonly long _timestamp = RuntimeHelper.GetTimestamp();

        public PendingSend(InstrumentedProducer<TKey, TValue> owner, DependencyContext context, string topic, Message<TKey, TValue>? message)
        {
            _owner = owner;
            _context = context;
            _topic = topic;
            _key = message is null ? string.Empty : KafkaTelemetry.FormatKey(message.Key);
            _size = message is null ? null : KafkaTelemetry.GetSize(message.Value);
        }

        public void Complete(Partition partition, Offset offset, Exception? exception)
        {
            try
            {
                var durationMs = RuntimeHelper.GetElapsedMilliseconds(_timestamp);
                _owner._engine.CaptureDependency(new TraceSnapshot
                {
                    OperationName = "Kafka publish " + _topic,
                    Category = TelemetryCategories.Messaging,
                    Kind = TelemetrySpanKind.Producer,
                    StartTimestampUtc = _startUtc,
                    DurationMs = durationMs,
                    Exception = exception != null ? DiagnosticExceptionInfo.FromException(exception) : null,
                    MessagingDetails = new MessagingDiagnosticInfo
                    {
                        System = KafkaTelemetry.System,
                        Operation = "publish",
                        Destination = _topic,
                        RoutingKey = _key,
                        Partition = partition.IsSpecial ? string.Empty : partition.Value.ToString(CultureInfo.InvariantCulture),
                        Offset = offset.IsSpecial ? string.Empty : offset.Value.ToString(CultureInfo.InvariantCulture),
                        BodySizeBytes = _size,
                        Server = _owner._options.BootstrapServers,
                        DurationMs = durationMs,
                        IsSuccess = exception is null,
                        ErrorMessage = exception?.Message ?? string.Empty
                    }
                }, _context);
            }
            catch
            {
                // Never affect message delivery
            }
        }
    }
}

internal static class KafkaTelemetry
{
    public const string System = "kafka";
    public const string TraceParentHeader = "traceparent";
    public const string TraceStateHeader = "tracestate";

    // Only simple keys are readable; serialized keys would need the application's serializer.
    public static string FormatKey(object? key) => key switch
    {
        string text => RuntimeHelper.Truncate(text, 256),
        int or long or Guid => Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty,
        _ => string.Empty
    };

    public static long? GetSize(object? value) => value switch
    {
        byte[] bytes => bytes.LongLength,
        string text => Encoding.UTF8.GetByteCount(text),
        _ => null
    };
}
