using RuntimeLens.Abstractions;
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.AspNetCore.Filters;
using RuntimeLens.Dashboard.Extensions;

var builder = WebApplication.CreateBuilder(args);

// Register RuntimeLens Core & Dashboard
builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = "MinimalApiSample";
    options.EnableDashboard = true;
    options.EnableLogging = true;
    options.EnableTracing = true;
    options.EnableMetrics = true;
    options.Filters.SlowRequestThresholdMs = 200.0;
});

builder.Services.AddRuntimeLensDashboard(options =>
{
    options.RoutePrefix = "/runtimelens";
});

var app = builder.Build();

app.UseRuntimeLens();
app.UseRuntimeLensDashboard();

app.MapGet("/", () => "RuntimeLens Minimal API Sample is running!");

app.MapGet("/api/items", (IRuntimeLens runtimeLens) =>
{
    runtimeLens.Metrics.Counter("items.fetched", "count").Increment();
    using var scope = runtimeLens.StartScope("GetItems", "MinimalAPI");
    scope.AddTag("items.count", "5");
    return Results.Ok(new[] { "Item 1", "Item 2", "Item 3", "Item 4", "Item 5" });
}).WithRuntimeLensProfiling("ListItems", "MinimalAPI");

app.MapGet("/api/slow-task", async (IRuntimeLens runtimeLens) =>
{
    using var scope = runtimeLens.StartScope("ExecuteSlowTask", "BackgroundWork");
    await Task.Delay(350);
    return Results.Ok(new { status = "completed", durationMs = 350 });
});

app.Run();
