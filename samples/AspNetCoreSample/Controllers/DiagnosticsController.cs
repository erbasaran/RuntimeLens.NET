using Microsoft.AspNetCore.Mvc;
using RuntimeLens.Abstractions;
using RuntimeLens.Attributes;

namespace AspNetCoreSample.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DiagnosticsController : ControllerBase
{
    private readonly IRuntimeLens _runtimeLens;

    public DiagnosticsController(IRuntimeLens runtimeLens)
    {
        _runtimeLens = runtimeLens;
    }

    [HttpGet("fast")]
    [ProfileMethod("FastEndpoint", "API")]
    public IActionResult FastOperation()
    {
        _runtimeLens.RecordMetric("fast_endpoint_calls", 1, "count");
        return Ok(new { status = "success", message = "Executed in under 5ms" });
    }

    [HttpGet("slow")]
    public async Task<IActionResult> SlowOperation()
    {
        using var scope = _runtimeLens.StartScope("SimulatedSlowOperation", "Database");
        scope.AddTag("db.statement", "SELECT * FROM LargeTable WHERE Id = 1");

        // Simulate 600ms query delay
        await Task.Delay(600);

        return Ok(new { status = "success", durationMs = 600 });
    }

    [HttpGet("allocate")]
    public IActionResult AllocateMemory()
    {
        using var scope = _runtimeLens.StartScope("MemoryAllocationOperation", "Compute");
        
        // Allocate 12 MB buffer to trigger high memory diagnostic rule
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
            _runtimeLens.TrackException(ex);
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
