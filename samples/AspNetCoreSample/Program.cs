using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Dashboard.Extensions;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

// Register RuntimeLens Core & AspNetCore Integration
builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = "AspNetCoreSample";
    options.Environment = builder.Environment.EnvironmentName;
    options.EnableDashboard = true;
    options.EnableLogging = true;
    options.EnableTracing = true;
    options.EnableMetrics = true;
    options.EnableSqlTracking = true;
    options.EnableHttpTracking = true;
    options.EnableMemoryTracking = true;
    options.EnableGcTracking = true;
    options.Sampling.Rate = 1.0;
    options.Filters.IgnoreNamespace("Microsoft");
});

// Register RuntimeLens Dashboard
builder.Services.AddRuntimeLensDashboard(options =>
{
    options.RoutePrefix = "/runtimelens";
    options.DefaultLanguage = "en";
    options.Authentication.Enabled = false;
});

var app = builder.Build();

app.UseRouting();

// Enable RuntimeLens telemetry middleware
app.UseRuntimeLens();

// Enable RuntimeLens Dashboard middleware
app.UseRuntimeLensDashboard();

app.MapControllers();

app.Run();
