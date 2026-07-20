using RuntimeLens.Abstractions;
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Dashboard.Extensions;

var builder = WebApplication.CreateBuilder(args);

// Register RuntimeLens Core & Dashboard
builder.Services.AddRuntimeLens(options =>
{
    options.EnableDashboard = true;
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
    using var scope = runtimeLens.StartScope("GetItems", "MinimalAPI");
    scope.AddTag("items.count", "5");
    return Results.Ok(new[] { "Item 1", "Item 2", "Item 3", "Item 4", "Item 5" });
});

app.MapGet("/api/slow-task", async (IRuntimeLens runtimeLens) =>
{
    using var scope = runtimeLens.StartScope("ExecuteSlowTask", "BackgroundWork");
    await Task.Delay(350);
    return Results.Ok(new { status = "completed", durationMs = 350 });
});

app.Run();
