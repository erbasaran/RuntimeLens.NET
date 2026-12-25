using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Dashboard.Extensions;
using RuntimeLens.Storage;
using Xunit;

namespace RuntimeLens.IntegrationTests;

/// <summary>Verifies the numbers and connections the dashboard shows against telemetry with known content.</summary>
public sealed class TelemetryApiTests : IAsyncLifetime
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private IHost _host = null!;
    private HttpClient _client = null!;
    private int _sequence;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = await StartHostAsync(services => { });
        _client = _host.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
    }

    private static async Task<IHost> StartHostAsync(Action<IServiceCollection> configure)
    {
        var host = new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .UseEnvironment(Environments.Development)
            .ConfigureServices(services =>
            {
                configure(services);
                services.AddRuntimeLens(options =>
                {
                    options.ServiceName = "collector";
                    options.EnableRuntimeMetrics = false;
                });
                services.AddRuntimeLensDashboard();
            })
            .Configure(app =>
            {
                app.UseRuntimeLens();
                app.UseRuntimeLensDashboard();
                app.Run(context => context.Response.WriteAsync("ok"));
            })).Build();
        await host.StartAsync(Ct);
        return host;
    }

    private IRuntimeLensStore Store => _host.Services.GetRequiredService<IRuntimeLensStore>();

    private TraceSnapshot Request(string service, string endpoint, double durationMs, int status = 200, string host = "", string? traceId = null, string parent = "", int secondsAgo = 60)
        => new()
        {
            TraceId = traceId ?? "t" + ++_sequence, SpanId = "s" + ++_sequence, ParentSpanId = parent, OperationName = endpoint, Endpoint = endpoint, Category = TelemetryCategories.Http,
            Kind = TelemetrySpanKind.Server, IsEntry = true, ServiceName = service, Environment = "production", InstanceId = service + "-1", StartTimestampUtc = Now.AddSeconds(-secondsAgo),
            DurationMs = durationMs, HttpStatusCode = status,
            HttpDetails = new HttpDiagnosticInfo { Method = endpoint.Split(' ')[0], Url = endpoint.Split(' ')[1], Host = host, StatusCode = status, IsOutgoing = false }
        };

    private TraceSnapshot Call(TraceSnapshot parent, string category, double durationMs, Action<TraceSnapshot> configure)
    {
        var span = new TraceSnapshot
        {
            TraceId = parent.TraceId, SpanId = "s" + ++_sequence, ParentSpanId = parent.SpanId, OperationName = category, Category = category, Kind = TelemetrySpanKind.Client,
            ServiceName = parent.ServiceName, Environment = parent.Environment, InstanceId = parent.InstanceId, StartTimestampUtc = parent.StartTimestampUtc.AddMilliseconds(1), DurationMs = durationMs
        };
        configure(span);
        return span;
    }

    private static HttpDiagnosticInfo Outgoing(string host, string path)
        => new() { Method = "GET", Url = $"http://{host}{path}", Host = host, StatusCode = 200, IsOutgoing = true };

    /// <summary>Browser → shop → orders → PostgreSQL, Redis, an external API, and a queue that the mailer consumes.</summary>
    private async Task SeedShopAsync(int requests = 1)
    {
        for (var i = 0; i < requests; i++)
        {
            var page = Request("shop", "GET /checkout", 120, host: "shop.example");
            var toOrders = Call(page, TelemetryCategories.HttpClient, 90, s => s.HttpDetails = Outgoing("orders:8080", "/orders"));
            var order = Request("orders", "POST /orders", 80, host: "orders:8080", traceId: page.TraceId, parent: toOrders.SpanId);
            var publish = Call(order, TelemetryCategories.Messaging, 2, s =>
            {
                s.Kind = TelemetrySpanKind.Producer;
                s.MessagingDetails = new MessagingDiagnosticInfo { System = "rabbitmq", Operation = "publish", Destination = "mails", Server = "mq:5672" };
            });
            await Store.StoreTracesBatchAsync(
            [
                page, toOrders, order, publish,
                Call(order, TelemetryCategories.Sql, 12, s => s.SqlDetails = new SqlDiagnosticInfo { CommandText = "SELECT * FROM orders", Provider = "Npgsql", Database = "shopdb", DataSource = "db:5432", IsSuccess = true }),
                Call(order, TelemetryCategories.Redis, 1, s => s.RedisDetails = new RedisDiagnosticInfo { Command = "GET", Key = "cart:1", Endpoint = "cache:6379", IsSuccess = true }),
                Call(order, TelemetryCategories.HttpClient, 40, s => s.HttpDetails = Outgoing("api.rates.example", "/eur")),
                new TraceSnapshot
                {
                    TraceId = page.TraceId, SpanId = "s" + ++_sequence, ParentSpanId = publish.SpanId, OperationName = "mails process", Category = TelemetryCategories.Messaging, Kind = TelemetrySpanKind.Consumer,
                    IsEntry = true, ServiceName = "mailer", Environment = "production", InstanceId = "mailer-1", StartTimestampUtc = Now.AddSeconds(-59), DurationMs = 30,
                    MessagingDetails = new MessagingDiagnosticInfo { System = "rabbitmq", Operation = "process", Destination = "mails", Server = "mq:5672" }
                }
            ], Ct);
        }
    }

    private async Task<JsonElement> GetAsync(string address)
    {
        var response = await _client.GetAsync("/runtimelens/api/" + address, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
    }

    [Fact]
    public async Task Topology_ShouldConnectClientsServicesAndDependencies()
    {
        await SeedShopAsync(3);

        var graph = await GetAsync("topology?range=15m");
        var nodes = graph.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!);
        var labels = nodes.Values.Select(n => (n.GetProperty("type").GetString(), n.GetProperty("label").GetString())).ToList();
        labels.Should().BeEquivalentTo(new (string?, string?)[]
        {
            ("clients", ""), ("service", "shop"), ("service", "orders"), ("service", "mailer"),
            ("database", "shopdb"), ("cache", "cache:6379"), ("http", "api.rates.example"), ("messaging", "mails")
        });

        string Name(string id) => nodes[id].GetProperty("label").GetString() is { Length: > 0 } label ? label : "clients";
        var edges = graph.GetProperty("edges").EnumerateArray().Select(e => $"{Name(e.GetProperty("source").GetString()!)}>{Name(e.GetProperty("target").GetString()!)}:{e.GetProperty("count").GetInt32()}").ToList();

        // The call from the shop to the orders API is a connection between services, not an external address.
        edges.Should().BeEquivalentTo("clients>shop:3", "shop>orders:3", "orders>shopdb:3", "orders>cache:6379:3", "orders>api.rates.example:3", "orders>mails:3", "mails>mailer:3");
        nodes["service:orders"].GetProperty("status").GetString().Should().Be("healthy");

        // A selected service is shown together with its direct neighbors, including its callers.
        var focused = await GetAsync("topology?range=15m&service=orders");
        focused.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("label").GetString()).Should().Contain("shop").And.NotContain("mailer");
    }

    [Fact]
    public async Task Topology_ShouldMarkFailingServicesAsCritical()
    {
        await Store.StoreTracesBatchAsync(Enumerable.Range(0, 20).Select(i => Request("payments", "POST /pay", 20, status: i < 5 ? 500 : 200)).ToList(), Ct);
        var graph = await GetAsync("topology?range=15m");
        var node = graph.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("label").GetString() == "payments");
        (node.GetProperty("status").GetString(), node.GetProperty("errorRatePercent").GetDouble()).Should().Be(("critical", 25.0));
    }

    [Fact]
    public async Task CategoryFilter_ShouldFindOutboundCalls()
    {
        await SeedShopAsync();

        var http = await GetAsync("traces?range=15m&category=HttpClient");
        http.GetProperty("totalCount").GetInt32().Should().Be(2);
        var item = http.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("serviceName").GetString() == "orders");
        item.GetProperty("detail").GetString().Should().Be("http://api.rates.example/eur");
        item.GetProperty("dependency").GetProperty("target").GetString().Should().Be("api.rates.example");

        (await GetAsync("traces?range=15m&category=SQL")).GetProperty("totalCount").GetInt32().Should().Be(1);
        (await GetAsync("traces?range=15m&category=REDIS")).GetProperty("totalCount").GetInt32().Should().Be(1);
        (await GetAsync("traces?range=15m&dependencySystem=postgresql&dependencyTarget=db:5432")).GetProperty("totalCount").GetInt32().Should().Be(1);

        var dimensions = (await GetAsync("status?range=15m&service=mailer")).GetProperty("dimensions");
        dimensions.GetProperty("services").EnumerateArray().Select(s => s.GetString()).Should().Equal("collector", "mailer", "orders", "shop");
        dimensions.GetProperty("categories").EnumerateArray().Select(s => s.GetString()).Should().Equal("HTTP", "HttpClient", "Messaging", "REDIS", "SQL");
    }

    [Fact]
    public async Task Aggregates_ShouldCoverMoreRequestsThanTheStoreKeeps()
    {
        // The in-memory store keeps 5000 spans, but every request counts.
        for (var batch = 0; batch < 12; batch++)
        {
            await Store.StoreTracesBatchAsync(Enumerable.Range(0, 1000).Select(i => Request("busy", "GET /items/{id}", (i % 100) + 1, status: i % 50 == 0 ? 503 : 200, secondsAgo: 30 + (batch * 20))).ToList(), Ct);
        }

        var overview = await GetAsync("overview?range=15m&service=busy");
        overview.GetProperty("totalTraces").GetInt32().Should().Be(12_000);
        overview.GetProperty("errorCount").GetInt32().Should().Be(240);
        overview.GetProperty("errorRatePercent").GetDouble().Should().Be(2);
        overview.GetProperty("avgLatencyMs").GetDouble().Should().BeApproximately(50.5, 0.01);
        overview.GetProperty("p95LatencyMs").GetDouble().Should().BeApproximately(95, 5);
        overview.GetProperty("maxLatencyMs").GetDouble().Should().Be(100);
        overview.GetProperty("series").GetProperty("points").EnumerateArray().Sum(p => p.GetProperty("count").GetInt32()).Should().Be(12_000);

        var apm = await GetAsync("apm/endpoints?range=15m&service=busy");
        apm.GetProperty("endpoints").GetArrayLength().Should().Be(1);
        apm.GetProperty("statusDistribution").GetProperty("s5xx").GetInt32().Should().Be(240);

        // Ranges that start with the oldest data keep a useful resolution.
        var all = await GetAsync("overview?range=all&service=busy");
        all.GetProperty("totalTraces").GetInt32().Should().Be(12_000);
        all.GetProperty("series").GetProperty("points").EnumerateArray().Count(p => p.GetProperty("count").GetInt32() > 0).Should().BeGreaterThan(5);
    }

    [Fact]
    public async Task Dependencies_ShouldBeGroupedByTarget()
    {
        await SeedShopAsync(2);
        var result = await GetAsync("dependencies?range=15m");
        var database = result.GetProperty("dependencies").EnumerateArray().Single(d => d.GetProperty("type").GetString() == "database");
        database.GetProperty("system").GetString().Should().Be("postgresql");
        database.GetProperty("count").GetInt32().Should().Be(2);
        database.GetProperty("services").EnumerateArray().Select(s => s.GetString()).Should().Equal("orders");
        database.GetProperty("operations")[0].GetProperty("operationName").GetString().Should().Be("SELECT orders");
    }

    [Fact]
    public async Task Exceptions_ShouldCountOneFailurePerRequest()
    {
        for (var i = 0; i < 3; i++)
        {
            var request = Request("orders", "POST /orders", 50, status: 500);
            request.Exception = new DiagnosticExceptionInfo { Type = "TimeoutException", Message = "Database did not answer" };
            var call = Call(request, TelemetryCategories.Sql, 40, s =>
            {
                s.SqlDetails = new SqlDiagnosticInfo { CommandText = "SELECT 1", Provider = "Npgsql", DataSource = "db:5432", IsSuccess = false };
                s.Exception = request.Exception;
            });
            await Store.StoreTracesBatchAsync([request, call], Ct);
        }

        var result = await GetAsync("exceptions?range=15m");
        result.GetProperty("totalExceptions").GetInt32().Should().Be(3);
        result.GetProperty("occurrences").GetArrayLength().Should().Be(3);
        var group = result.GetProperty("groups").EnumerateArray().Single();
        group.GetProperty("latestMessage").GetString().Should().Be("Database did not answer");
        group.GetProperty("affectedEndpoints")[0].GetString().Should().Be("POST /orders");
    }

    [Fact]
    public async Task LogStream_ShouldSendSeverityByName()
    {
        using var stream = await _client.GetStreamAsync("/runtimelens/api/logs/stream", Ct);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(Ct) is { } line && line != "event: ready") { }

        _host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Shop.Checkout").LogWarning("Stock is low");

        string? data = null;
        while (data is null || data == "{}")
        {
            var line = await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            if (line?.StartsWith("data: ", StringComparison.Ordinal) == true) data = line.Substring(6);
        }
        using var record = JsonDocument.Parse(data);
        record.RootElement.GetProperty("severity").GetString().Should().Be("Warning");
        record.RootElement.GetProperty("message").GetString().Should().Be("Stock is low");
    }

    [Fact]
    public async Task Routing_ShouldDistinguishUnknownAddressesFromWrongMethods()
    {
        (await _client.GetAsync("/runtimelens/api/nothing", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.GetAsync("/runtimelens/api/clear", Ct)).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await _client.GetAsync("/runtimelens/api/traces/", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OpenAlerts_ShouldIncludeThoseFromBeforeARestartAndOfOtherInstances()
    {
        // The rule engine of this process has never seen these alerts.
        DiagnosticAlert Alert(string id, string service, DateTime at) => new() { Id = id, RuleId = "RL001_SLOW_REQUEST", RuleName = "Slow", TraceId = "t-" + id, ServiceName = service, Environment = "production", TimestampUtc = at };
        await Store.StoreAlertAsync(Alert("open", "orders", Now.AddMinutes(-20)), Ct);
        await Store.StoreAlertAsync(Alert("other", "billing", Now.AddMinutes(-5)), Ct);
        await Store.StoreAlertAsync(Alert("done", "orders", Now.AddMinutes(-10)), Ct);
        await Store.UpdateAlertStateAsync("done", AlertState.Resolved, cancellationToken: Ct);
        await Store.StoreAlertAsync(Alert("old", "orders", Now.AddDays(-3)), Ct);
        await Store.UpdateAlertStateAsync("old", AlertState.Acknowledged, "ops", Ct);

        async Task<string?[]> OpenAsync(string query) => (await GetAsync("alerts" + query)).EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToArray();
        (await OpenAsync(string.Empty)).Should().Equal("other", "open");
        (await OpenAsync("?service=orders")).Should().Equal("open");
        (await OpenAsync("?env=staging")).Should().BeEmpty();
        (await GetAsync("overview?range=15m")).GetProperty("activeAlerts").GetInt32().Should().Be(2);
        (await GetAsync("status")).GetProperty("activeAlerts").GetInt32().Should().Be(2);

        async Task PostAsync(string address)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address);
            request.Headers.Add("X-RuntimeLens-CSRF", "1");
            (await _client.SendAsync(request, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        await PostAsync("/runtimelens/api/alerts/open/acknowledge");
        (await GetAsync("alerts?service=orders")).EnumerateArray().Single().GetProperty("state").GetString().Should().Be("Acknowledged");
        await PostAsync("/runtimelens/api/alerts/clear");
        (await OpenAsync(string.Empty)).Should().BeEmpty();
    }

    [Fact]
    public async Task Charts_ShouldHaveTheRequestedResolutionAndPercentiles()
    {
        await Store.StoreTracesBatchAsync(Enumerable.Range(1, 100).Select(i => Request("shop", "GET /", i, secondsAgo: i * 30)).ToArray(), Ct);

        async Task<int> CountPoints(string query) => (await GetAsync("overview?range=1h" + query)).GetProperty("series").GetProperty("points").GetArrayLength();
        var usual = await CountPoints("");
        usual.Should().BeInRange(50, 66);
        (await CountPoints("&points=120")).Should().BeInRange(100, 130);
        (await CountPoints("&points=999999")).Should().BeLessThanOrEqualTo(361, "the resolution is limited");
        (await CountPoints("&points=abc")).Should().BeCloseTo(usual, 1);

        var apm = await GetAsync("apm/endpoints?range=1h");
        var (p50, p95, p99) = (apm.GetProperty("p50LatencyMs").GetDouble(), apm.GetProperty("p95LatencyMs").GetDouble(), apm.GetProperty("p99LatencyMs").GetDouble());
        p50.Should().BeInRange(45, 56);
        p95.Should().BeInRange(88, 101);
        p99.Should().BeInRange(p95, 101);
    }

    [Fact]
    public async Task Metrics_ShouldCoverTheWholeRangeEvenWithManySeries()
    {
        // 20 series with a value every 10 seconds are 7,200 rows an hour, more than a store returns at once.
        var points = Enumerable.Range(0, 350).SelectMany(i => Enumerable.Range(0, 20).Select(s => new MetricPoint
        {
            Name = "queue.depth", Type = MetricType.Gauge, Value = s, ServiceName = "shop", TimestampUtc = Now.AddSeconds(-i * 10), Tags = { ["queue"] = "q" + s }
        })).ToArray();
        await Store.StoreMetricsBatchAsync(points, Ct);

        var series = (await GetAsync("metrics?range=1h&name=queue.depth")).GetProperty("series");
        series.GetArrayLength().Should().Be(12);
        foreach (var line in series.EnumerateArray())
        {
            var times = line.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("timestampUtc").GetDateTime()).ToList();
            (times[^1] - times[0]).Should().BeGreaterThan(TimeSpan.FromMinutes(55));
            times.Should().BeInAscendingOrder().And.HaveCountGreaterThan(80);
        }
    }

    [Theory]
    [InlineData("all")]
    [InlineData("6h")]
    public async Task Runtime_ShouldCoverTheWholeRange(string range)
    {
        // Two instances with 900 samples each are more than the page reads at once.
        await Store.StoreRuntimeSnapshotsBatchAsync(Enumerable.Range(0, 1800).Select(i => new RuntimeMetricsSnapshot
        {
            TimestampUtc = Now.AddSeconds(-i / 2 * 10), ServiceName = "shop", InstanceId = "shop-" + i % 2, CpuUsagePercent = i % 100
        }).ToArray(), Ct);

        var instances = (await GetAsync($"runtime?range={range}&service=shop")).GetProperty("instances").EnumerateArray().ToList();
        instances.Should().HaveCount(2);
        foreach (var instance in instances)
        {
            var times = instance.GetProperty("history").EnumerateArray().Select(p => p.GetProperty("timestampUtc").GetDateTime()).ToList();
            (times[^1] - times[0]).Should().BeGreaterThan(TimeSpan.FromMinutes(145), "the samples cover 150 minutes");
        }
    }

    [Fact]
    public async Task UnavailableStore_ShouldBeReportedAsSuch()
    {
        // A database server that does not answer is a temporary condition the user interface recovers from.
        using var host = await StartHostAsync(services => services.AddSingleton<IRuntimeLensStore>(new StorageProviderAdapter(new UnavailableStore())));
        using var client = host.GetTestClient();
        var response = await client.GetAsync("/runtimelens/api/overview?range=15m", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("STORAGE_UNAVAILABLE");
        await host.StopAsync(CancellationToken.None);
    }

    private sealed class UnavailableStore : IStorageProvider
    {
        private static TimeoutException Error => new("The server did not respond.");
        public ValueTask StoreAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default) => throw Error;
        public ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesAsync(int limit = 100, int offset = 0, CancellationToken cancellationToken = default) => throw Error;
        public ValueTask<PagedQueryResult<TraceSnapshot>> QueryTracesAsync(TraceQueryOptions queryOptions, CancellationToken cancellationToken = default) => throw Error;
        public ValueTask<TraceSnapshot?> GetTraceByIdAsync(string traceId, CancellationToken cancellationToken = default) => throw Error;
        public ValueTask<IReadOnlyList<TraceSnapshot>> SearchTracesAsync(string query, CancellationToken cancellationToken = default) => throw Error;
        public ValueTask ClearAsync(CancellationToken cancellationToken = default) => default;
    }
}
