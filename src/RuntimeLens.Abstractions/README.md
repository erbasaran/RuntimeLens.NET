# RuntimeLens.Abstractions

**Zero-dependency contracts, telemetry models, alerting/notification DTOs, and extensibility interfaces for [RuntimeLens](https://github.com/erbasaran/RuntimeLens.NET).**

Install this lightweight package in domain/application class libraries, and custom storage or alert notification plugins, without taking dependencies on ASP.NET Core, SQLite, or the Dashboard UI.

## Installation

```bash
dotnet add package RuntimeLens.Abstractions
```

**Supported Target Frameworks:** `netstandard2.0`, `net8.0`, `net9.0`, `net10.0`, `net11.0` · **Zero Third-Party Dependencies**

## What's Included

- **Core instrumentation interfaces**: `IRuntimeLens`, `ISpanScope`, `IMetricsRegistry`, `IDataMasker`
- **Storage & persistence contracts**: `IRuntimeLensStore`, `IStorageProvider`, `ISpanRollupStore`, `IServiceLinkStore`, `IRuntimeLensUserStore`, `INotificationConfigStore`, `IExportProvider`
- **Alerting, filtering & plugin contracts**: `IDiagnosticRule`, `IAlertRule`, `INotificationProvider`, `ISamplingStrategy`, `IRuntimeLensFilter`, `IPlugin`
- **Telemetry & security models**:
  - `TraceSnapshot`, `CallTreeNode`, `LogRecord`, `MetricPoint`, `RuntimeMetricsSnapshot`, `DiagnosticAlert`, `TelemetryIngestBatch`, `RetentionPolicy`, `SpanRollup`
  - `AlertNotificationSettings`, `AlertNotificationChannel` (`Email`, `Webhook`, `Telegram`, per-channel `CooldownMinutes` & `ServiceFilter`), `NotificationDeliveryRecord`
  - `DashboardUser` (roles + `AllServicesAccess` / `AllowedServices`), `DashboardAuditEntry`, `DashboardDefinition`

## Example 1: Manual Instrumentation in a Domain Library

```csharp
using RuntimeLens.Abstractions;

public sealed class OrderProcessor(IRuntimeLens runtimeLens)
{
    public async Task ProcessOrderAsync(string orderId)
    {
        using var scope = runtimeLens.StartScope("ProcessOrder", category: "Business");
        scope.AddTag("order.id", orderId);

        runtimeLens.Metrics.Counter("orders.processed", "count").Increment();
        await Task.Delay(25);
    }
}
```

## Example 2: Consuming a Message

`StartConsumerScope` continues the trace of the sender, for brokers without built-in support:

```csharp
using var scope = runtimeLens.StartConsumerScope("ibmmq", "ORDERS.IN", traceParent: message.GetStringProperty("traceparent"));
await handler.HandleAsync(message);
```

## Example 3: Custom Alert Notification Provider

```csharp
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

public sealed class PagerDutyNotificationProvider : INotificationProvider
{
    public string Name => "PagerDuty";

    public ValueTask NotifyAsync(DiagnosticAlert alert, CancellationToken ct = default)
    {
        if (alert.Severity < AlertSeverity.Critical) return ValueTask.CompletedTask;
        // Forward critical alerts to your incident workflow
        return ValueTask.CompletedTask;
    }
}
```

## Documentation & Source

- [GitHub Repository](https://github.com/erbasaran/RuntimeLens.NET)
- [Configuration Reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md)
- [Central Collector & Docker Guide](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CENTRAL_COLLECTOR.md)
