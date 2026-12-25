using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens;

/// <summary>
/// Records message processing for brokers without built-in instrumentation.
/// </summary>
public static class RuntimeLensMessagingExtensions
{
    /// <summary>
    /// Starts the entry span of a consumed message. Dispose the returned scope once the message has been handled.
    /// </summary>
    /// <param name="runtimeLens">The engine.</param>
    /// <param name="system">Broker product, for example <c>ibmmq</c> or <c>aws_sqs</c>.</param>
    /// <param name="destination">Queue or topic the message was read from.</param>
    /// <param name="traceParent">W3C <c>traceparent</c> value sent with the message, which links the span to its producer.</param>
    /// <param name="traceState">W3C <c>tracestate</c> value sent with the message.</param>
    /// <param name="messageId">Broker message identifier.</param>
    /// <param name="consumerGroup">Consumer group or subscription.</param>
    /// <param name="server">Broker address.</param>
    public static ISpanScope StartConsumerScope(
        this IRuntimeLens runtimeLens,
        string system,
        string destination,
        string? traceParent = null,
        string? traceState = null,
        string? messageId = null,
        string? consumerGroup = null,
        string? server = null)
    {
        if (runtimeLens is null) throw new ArgumentNullException(nameof(runtimeLens));
        if (string.IsNullOrWhiteSpace(system)) throw new ArgumentException("A broker system is required.", nameof(system));

        var operationName = $"{Collectors.ActivitySpanConverter.GetDisplayName(system)} process {destination}".TrimEnd();
        if (runtimeLens is not RuntimeLensEngine engine) return runtimeLens.StartScope(operationName, TelemetryCategories.Messaging);

        return engine.StartConsumerScope(operationName, new MessagingDiagnosticInfo
        {
            System = system,
            Operation = "process",
            Destination = destination ?? string.Empty,
            MessageId = messageId ?? string.Empty,
            ConsumerGroup = consumerGroup ?? string.Empty,
            Server = server ?? string.Empty
        }, traceParent, traceState);
    }
}
