using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using RuntimeLens.Abstractions;
using RuntimeLens.Attributes;

namespace AspNetCoreSample.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DiagnosticsController : ControllerBase
{
    private readonly IRuntimeLens _runtimeLens;
    private readonly ILogger<DiagnosticsController> _logger;

    public DiagnosticsController(IRuntimeLens runtimeLens, ILogger<DiagnosticsController> logger)
    {
        _runtimeLens = runtimeLens;
        _logger = logger;
    }

    [HttpGet("fast")]
    [ProfileMethod("FastEndpoint", "API")]
    public IActionResult FastOperation()
    {
        _runtimeLens.Metrics.Counter("sample.fast.calls", "count").Increment();
        _runtimeLens.RecordMetric("fast_endpoint_calls", 1, "count");
        _logger.LogInformation("Executed fast diagnostic endpoint for request {RequestPath}", HttpContext.Request.Path.Value);
        return Ok(new { status = "success", message = "Executed in under 5ms" });
    }

    [HttpGet("orders/{id:int}")]
    [ProfileMethod("GetOrder", "API")]
    public IActionResult GetOrder(int id)
    {
        _runtimeLens.AddTag("order.id", id.ToString());
        _runtimeLens.Metrics.Histogram("sample.order.lookup_ms", "ms").Record(4.2);
        _logger.LogInformation("Fetched order {OrderId} for customer lookup", id);
        return Ok(new { orderId = id, status = "shipped" });
    }

    [HttpGet("slow")]
    public async Task<IActionResult> SlowOperation()
    {
        using var scope = _runtimeLens.StartScope("SimulatedSlowOperation", "Database");
        scope.AddTag("db.statement", "SELECT * FROM LargeTable WHERE Id = 1");

        await Task.Delay(600);

        return Ok(new { status = "success", durationMs = 600 });
    }

    [HttpGet("allocate")]
    public IActionResult AllocateMemory()
    {
        using var scope = _runtimeLens.StartScope("MemoryAllocationOperation", "Compute");

        byte[] buffer = new byte[12 * 1024 * 1024];
        Array.Fill(buffer, (byte)0x42);

        return Ok(new { status = "allocated", bytes = buffer.Length });
    }

    [HttpGet("error")]
    public IActionResult TriggerError()
    {
        try
        {
            throw new InvalidOperationException("Simulated runtime error for diagnostic testing.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Simulated runtime failure occurred.");
            _runtimeLens.TrackException(ex);
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
