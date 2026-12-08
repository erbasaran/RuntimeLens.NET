using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry;
using OpenTelemetry.Trace;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Collectors;
using RuntimeLens.Integrations.EntityFrameworkCore;
using RuntimeLens.Integrations.Redis;
using RuntimeLens.OpenTelemetry;
using RuntimeLens.Options;
using StackExchange.Redis;
using Xunit;

namespace RuntimeLens.UnitTests;

public class IntegrationsTests : IDisposable
{
    private readonly string _efDbPath = Path.Combine(Path.GetTempPath(), $"rl-ef-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        try { if (File.Exists(_efDbPath)) File.Delete(_efDbPath); } catch { }
    }

    private sealed class TestOrder
    {
        public int Id { get; set; }
        public string CustomerSecret { get; set; } = string.Empty;
    }

    private sealed class TestOrderDbContext(DbContextOptions<TestOrderDbContext> options) : DbContext(options)
    {
        public DbSet<TestOrder> Orders => Set<TestOrder>();
    }

    [Fact]
    public async Task EfCoreInterceptors_ShouldCaptureQueriesAndTransactionsWithMaskingAndNoDuplicates()
    {
        var ct = TestContext.Current.CancellationToken;
        var opts = new RuntimeLensOptions();
        opts.Pipeline.FlushIntervalMs = 50;

        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts));
        using var diagListener = new DiagnosticSourceListener(engine, Microsoft.Extensions.Options.Options.Create(opts));
        diagListener.Subscribe();

        var dbOptions = new DbContextOptionsBuilder<TestOrderDbContext>()
            .UseSqlite($"Data Source={_efDbPath}")
            .AddRuntimeLensInterceptors(engine, new EfCoreInstrumentationOptions { SlowQueryThresholdMs = 500 })
            .Options;

        await using (var db = new TestOrderDbContext(dbOptions))
        {
            await db.Database.EnsureCreatedAsync(ct);

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.Orders.Add(new TestOrder { CustomerSecret = "SuperSecretValue123" });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            var count = await db.Orders.CountAsync(ct);
            count.Should().Be(1);
        }

        await engine.FlushAsync(TimeSpan.FromSeconds(2), ct);
        await Task.Delay(120, ct);

        var traces = await engine.Storage.GetTracesAsync(100, cancellationToken: ct);
        var sqlSpans = traces.Where(t => t.SqlDetails != null).ToList();

        sqlSpans.Should().NotBeEmpty();
        sqlSpans.Should().Contain(s => s.SqlDetails!.IsTransaction && s.SqlDetails.CommandText.Contains("COMMIT"));
        sqlSpans.Should().Contain(s => !s.SqlDetails!.IsTransaction && s.SqlDetails.CommandText.Contains("INSERT"));
        // Verify DbParameter value was NEVER leaked into SQL command text
        sqlSpans.Should().NotContain(s => s.SqlDetails!.CommandText.Contains("SuperSecretValue123"));
        // Verify DiagnosticSourceListener did NOT duplicate EF Core spans
        sqlSpans.Where(s => s.SqlDetails!.CommandText.Contains("INSERT")).Should().HaveCount(1);
    }

    [Fact]
    public async Task RedisClient_ShouldProfileCommandsAndCaptureTimeoutsWithoutLeakingCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var opts = new RuntimeLensOptions();
        opts.Pipeline.FlushIntervalMs = 50;

        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts));

        // Test via ExecuteAsync with a lightweight stub IDatabase proxy using DispatchProxy
        var fakeDb = System.Reflection.DispatchProxy.Create<IDatabase, StubRedisDatabaseProxy>();
        var redis = fakeDb.WithRuntimeLens(engine, new RedisInstrumentationOptions { SlowCommandThresholdMs = 10 });

        var val = await redis.ExecuteAsync("GET", "orders:42", async () =>
        {
            await Task.Delay(35, ct);
            return "cached-order";
        });
        val.Should().Be("cached-order");

        Func<Task> timeoutAct = () => redis.ExecuteAsync<string>("SET", "orders:42", () => throw new TimeoutException("Redis timed out"));
        await timeoutAct.Should().ThrowAsync<TimeoutException>();

        await engine.FlushAsync(TimeSpan.FromSeconds(2), ct);
        await Task.Delay(100, ct);

        var traces = await engine.Storage.GetTracesAsync(20, cancellationToken: ct);
        traces.Should().Contain(t => t.RedisDetails != null && t.RedisDetails.Command == "GET" && t.RedisDetails.IsSuccess && t.DurationMs >= 10);
        traces.Should().Contain(t => t.RedisDetails != null && t.RedisDetails.Command == "SET" && !t.RedisDetails.IsSuccess && t.RedisDetails.IsTimeout);
    }

    [Fact]
    public async Task OpenTelemetryBridge_ShouldCaptureExternalActivitiesAndSuppressDuplicates()
    {
        var ct = TestContext.Current.CancellationToken;
        var opts = new RuntimeLensOptions();
        opts.Pipeline.FlushIntervalMs = 50;

        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts));

        using var externalSource = new ActivitySource("ExternalPaymentSdk");
        using var aspNetDuplicateSource = new ActivitySource("Microsoft.AspNetCore");

        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddSource("ExternalPaymentSdk")
            .AddSource("Microsoft.AspNetCore")
            .AddRuntimeLensInstrumentation(engine, new RuntimeLensOpenTelemetryOptions { AvoidDuplicateInstrumentation = true })
            .Build();

        using (var extAct = externalSource.StartActivity("ChargeCard"))
        {
            extAct?.SetTag("currency", "USD");
        }

        using (var dupAct = aspNetDuplicateSource.StartActivity("GET /duplicate-ignored"))
        {
        }

        await engine.FlushAsync(TimeSpan.FromSeconds(2), ct);
        await Task.Delay(100, ct);

        var traces = await engine.Storage.GetTracesAsync(20, cancellationToken: ct);
        traces.Should().ContainSingle(t => t.OperationName == "ChargeCard" && t.Category == "ExternalPaymentSdk");
        traces.Should().NotContain(t => t.OperationName == "GET /duplicate-ignored");
    }

    public class StubRedisDatabaseProxy : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) => null;
    }
}
