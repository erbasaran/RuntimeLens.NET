using System.Diagnostics;
using System.Text.Json;
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Storage.SQLite;

namespace RuntimeLens.LoadTest;

/// <summary>Counters of the server process, read before and after each measurement.</summary>
internal sealed record ServerStats(double CpuMs, long AllocatedBytes, int Gen2Collections, double GcPauseMs, long WorkingSet, long Recorded, long Dropped);

/// <summary>The application under test: a small JSON API which writes one log entry per request.</summary>
internal static class LoadTestServer
{
    private sealed record OrderLine(int Product, string Name, int Quantity, decimal Price);
    private sealed record Order(int Id, string Customer, DateTime CreatedUtc, OrderLine[] Lines, decimal Total);

    public static async Task RunAsync(string mode, int port, string directory)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        if (mode != "none")
        {
            builder.Services.AddRuntimeLens(options =>
            {
                options.ServiceName = "LoadTest";
                options.Filters.IgnorePath("/_stats");
                if (mode == "sampled") options.Sampling.Rate = 0.1;
                if (mode == "offline") options.SendToCollector("http://127.0.0.1:9/runtimelens/ingest", "key");
            });
            if (mode == "sqlite") builder.Services.AddRuntimeLensSqliteStorage(Path.Combine(directory, "telemetry.db"));
        }

        var app = builder.Build();
        if (mode != "none") app.UseRuntimeLens();

        app.MapGet("/orders/{id:int}", (int id, HttpContext context, ILogger<Order> logger) =>
        {
            var lines = new OrderLine[20];
            for (var i = 0; i < lines.Length; i++) lines[i] = new OrderLine(id + i, "Product " + i, 1 + i % 4, 9.95m + i);
            var order = new Order(id, "Customer " + id, DateTime.UtcNow, lines, lines.Sum(l => l.Price * l.Quantity));
            logger.LogInformation("Order {OrderId} with {Lines} lines loaded", id, lines.Length);

            var body = JsonSerializer.SerializeToUtf8Bytes(order);
            context.Response.ContentType = "application/json";
            context.Response.ContentLength = body.Length;
            return context.Response.Body.WriteAsync(body).AsTask();
        });

        app.MapGet("/_stats", (IServiceProvider services) =>
        {
            var process = Process.GetCurrentProcess();
            var pipeline = (services.GetService<RuntimeLens.Abstractions.IRuntimeLens>() as RuntimeLensEngine)?.GetPipelineStats();
            return Results.Json(new ServerStats(
                process.TotalProcessorTime.TotalMilliseconds, GC.GetTotalAllocatedBytes(), GC.CollectionCount(2), GC.GetTotalPauseDuration().TotalMilliseconds,
                process.WorkingSet64, pipeline?.ProcessedCount ?? 0, pipeline?.DroppedCount ?? 0));
        });

        await app.RunAsync();
    }
}
