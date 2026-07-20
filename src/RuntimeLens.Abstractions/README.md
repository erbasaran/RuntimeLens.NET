# RuntimeLens.Abstractions

[![NuGet Version](https://img.shields.io/nuget/v/RuntimeLens.Abstractions.svg)](https://www.nuget.org/packages/RuntimeLens.Abstractions)
[![License](https://img.shields.io/badge/License-MIT-blue.svg)](../../LICENSE)

Light-weight contracts, interfaces, and data models for **RuntimeLens** diagnostics platform. Zero external dependencies.

---

## Target Frameworks

- `.NET Standard 2.0` | `.NET 8.0` | `.NET 9.0` | `.NET 10.0`

---

## Core Interfaces

| Interface | Key Members | Description |
|---|---|---|
| `IRuntimeLens` | `StartScope`, `TrackException`, `AddTag`, `RecordMetric`, `RecordLog`, `CaptureSnapshot` | Primary entry point for manual trace recording and telemetry management. |
| `ISpanScope` | `TraceId`, `SpanId`, `AddTag`, `RecordMetric`, `TrackException`, `Dispose`, `DisposeAsync` | Active span scope (`IDisposable`, `IAsyncDisposable`) tracking execution duration and allocations. |
| `IStorageProvider` | `StoreAsync`, `GetTracesAsync`, `QueryTracesAsync`, `GetTraceByIdAsync`, `SearchTracesAsync`, `ClearAsync` | Persistence abstraction for trace snapshot queries and storage backends. |
| `IPlugin` | `Name`, `InitializeAsync`, `OnTraceCapturedAsync` | Extensibility hook invoked asynchronously when a trace snapshot is captured. |
| `IDiagnosticRule` | `RuleId`, `Name`, `Evaluate(snapshot, out reason)` | Diagnostic evaluation rule contract. |
| `IAlertRule` | `RuleId`, `Evaluate(snapshot, out alert)` | Diagnostic alert rule contract. |

---

## Data Models

### `TraceSnapshot`

| Property | Type | Description |
|---|---|---|
| `TraceId` / `SpanId` / `ParentSpanId` | `string` | Correlation IDs defining the execution tree structure. |
| `OperationName` / `Category` | `string` | Operation identifier (e.g. `GET /api/orders`) and classification tag. |
| `StartTimestampUtc` / `DurationMs` | `DateTime` / `double` | Execution start time (UTC) and total duration in milliseconds. |
| `MemoryAllocatedBytes` | `long` | Managed memory bytes allocated during span lifecycle. |
| `Gen0Collections` / `Gen1Collections` / `Gen2Collections` | `int` | Garbage collection frequency counts during span lifecycle. |
| `ThreadId` / `ThreadName` | `int` / `string` | Execution thread info. |
| `Exception` | `DiagnosticExceptionInfo?` | Exception message, type, and stack trace (if thrown). |
| `SqlDetails` / `HttpDetails` / `RedisDetails` | `*DiagnosticInfo?` | Target-specific diagnostic payloads for database, web, or cache calls. |
| `CallTree` | `CallTreeNode` | Root node of nested child execution spans forming the flame graph. |
| `Tags` / `Metrics` / `Logs` | `List<*>` | Key-value tags, numerical metrics, and string logs recorded in span. |

---

## Code Examples

### 1. Manual Span Profiling

```csharp
using RuntimeLens.Abstractions;

public class OrderService
{
    private readonly IRuntimeLens _lens;

    public OrderService(IRuntimeLens lens)
    {
        _lens = lens; // Inject telemetry engine
    }

    public async Task ProcessOrderAsync(string orderId, decimal amount)
    {
        // Start root trace scope (automatically tracks duration & memory allocations)
        using var rootSpan = _lens.StartScope("ProcessOrder", category: "Orders");
        
        // Attach diagnostic tags and metrics to the root scope
        rootSpan.AddTag("order.id", orderId);
        rootSpan.RecordMetric("order.amount", (double)amount, unit: "TRY");

        try
        {
            // Start nested child span scope
            using (var dbSpan = _lens.StartScope("SaveToDatabase", category: "Database"))
            {
                dbSpan.AddTag("db.statement", "INSERT INTO Orders ...");
                await Task.Delay(30); // Simulate database operation
            } // Child span disposed & recorded
        }
        catch (Exception ex)
        {
            // Track exception details on root span
            rootSpan.TrackException(ex);
            throw;
        }
    } // Root span disposed, completed & flushed
}
```

---

### 2. Custom Extensibility Plugin (`IPlugin`)

```csharp
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

public class HighLatencyAlertPlugin : IPlugin
{
    // Unique identifier for the plugin
    public string Name => "HighLatencyAlertPlugin";

    // Called once when the plugin is registered with the engine
    public ValueTask InitializeAsync(IRuntimeLens runtimeLens, CancellationToken cancellationToken = default)
    {
        // Perform initialization if needed
        return ValueTask.CompletedTask;
    }

    // Executed asynchronously whenever a trace snapshot is captured
    public ValueTask OnTraceCapturedAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        // Check if operation execution exceeded 1000ms threshold
        if (snapshot.DurationMs > 1000.0)
        {
            // Trigger external notification or logging
            Console.WriteLine($"[ALERT] Slow Operation: {snapshot.OperationName} ({snapshot.DurationMs:F2}ms)");
        }

        return ValueTask.CompletedTask;
    }
}
```

---

### 3. Custom Diagnostic Rule (`IDiagnosticRule` & `IAlertRule`)

```csharp
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

public class MemorySpikeRule : IDiagnosticRule, IAlertRule
{
    public string RuleId => "RL101_MEMORY_SPIKE";
    public string Name => "Memory Spike Rule";

    // Evaluates trace snapshot for diagnostic warnings
    public bool Evaluate(TraceSnapshot snapshot, out string reason)
    {
        const long thresholdBytes = 10 * 1024 * 1024; // 10 MB threshold
        if (snapshot.MemoryAllocatedBytes > thresholdBytes)
        {
            reason = $"[{snapshot.OperationName}] Memory allocation ({snapshot.MemoryAllocatedBytes / 1024 / 1024} MB) exceeded 10 MB threshold.";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    // Evaluates trace snapshot and constructs alert object
    public bool Evaluate(TraceSnapshot snapshot, out DiagnosticAlert? alert)
    {
        if (Evaluate(snapshot, out string reason))
        {
            alert = new DiagnosticAlert
            {
                RuleName = Name,
                Message = reason,
                Severity = AlertSeverity.Warning, // Severity levels: Info, Warning, Critical
                TraceId = snapshot.TraceId
            };
            return true;
        }

        alert = null;
        return false;
    }
}
```

---

## Learn More

👉 [RuntimeLens GitHub Repository](https://github.com/erbasaran/RuntimeLens.NET)
