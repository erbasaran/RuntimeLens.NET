using System.Data.Common;
using AwesomeAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;
using Oracle.ManagedDataAccess.Client;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Storage;
using RuntimeLens.Storage.Oracle;
using RuntimeLens.Storage.PostgreSql;
using RuntimeLens.Storage.SQLite;
using RuntimeLens.Storage.SqlServer;
using Xunit;

namespace RuntimeLens.UnitTests;

/// <summary>
/// Every store must return the same rows for the same filter. Database servers are covered when a connection string is
/// provided in RUNTIMELENS_TEST_POSTGRES, RUNTIMELENS_TEST_SQLSERVER, or RUNTIMELENS_TEST_ORACLE.
/// </summary>
public sealed class StorageContractTests
{
    public enum Store { InMemory, JsonLines, Sqlite, SqliteSingleFile, SqliteUpgraded, PostgreSql, SqlServer, Oracle }

    public static TheoryData<Store> Stores => new(Enum.GetValues<Store>());

    /// <summary>Stores that also keep dashboards, users, and settings.</summary>
    public static TheoryData<Store> CatalogStores => new(Store.Sqlite, Store.PostgreSql, Store.SqlServer, Store.Oracle);

    /// <summary>Stores that several processes write to at the same time.</summary>
    public static TheoryData<Store> SharedStores => new(Store.PostgreSql, Store.SqlServer, Store.Oracle);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTime Now = Floor(DateTime.UtcNow);

    private static DateTime Floor(DateTime value) => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);

    [Theory, MemberData(nameof(Stores))]
    public async Task TraceFilters(Store kind)
    {
        await using var fixture = Fixture.Create(kind);
        var store = fixture.Store;
        await store.StoreTracesBatchAsync(CreateTraces(), Ct);
        // A sender that did not receive the acknowledgement repeats its batch.
        await store.StoreTracesBatchAsync(CreateTraces(), Ct);

        async Task<string[]> Find(Action<TraceQueryOptions> configure)
        {
            var options = new TraceQueryOptions { PageSize = 50 };
            configure(options);
            var result = await store.QueryTracesAsync(options, Ct);
            result.TotalCount.Should().Be(result.Items.Count);
            return result.Items.Select(s => s.SpanId).ToArray();
        }

        // Only units of work are listed by default, newest first.
        (await Find(_ => { })).Should().Equal("consumer", "failed", "order");
        (await Find(o => o.IncludeChildSpans = true)).Should().HaveCount(7);

        // The category filter reaches child spans, which is what the HttpClient, SQL, and Redis filters depend on.
        (await Find(o => o.Category = TelemetryCategories.HttpClient)).Should().Equal("http-out");
        (await Find(o => o.Category = "httpclient")).Should().Equal("http-out");
        (await Find(o => o.Category = TelemetryCategories.Http)).Should().Equal("failed", "order");
        (await Find(o => o.Category = TelemetryCategories.Sql)).Should().Equal("sql");
        (await Find(o => o.Category = TelemetryCategories.Messaging)).Should().Equal("consumer", "publish");

        (await Find(o => o.OnlyErrors = true)).Should().Equal("failed");
        (await Find(o => { o.OnlySlow = true; o.SlowThresholdMs = 200; })).Should().Equal("order");
        (await Find(o => o.ServiceName = "ORDERS")).Should().Equal("failed", "order");
        (await Find(o => o.Environment = "staging")).Should().Equal("failed");
        (await Find(o => o.Endpoint = "GET /orders/{id}")).Should().Equal("order");
        (await Find(o => o.AllowedServices = ["mailer"])).Should().Equal("consumer");
        (await Find(o => o.AllowedServices = [])).Should().BeEmpty();
        (await Find(o => o.FromUtc = Now.AddMinutes(-2.5))).Should().Equal("consumer", "failed");
        (await Find(o => o.ToUtc = Now.AddMinutes(-2.5))).Should().Equal("order");
        (await Find(o => { o.DependencySystem = "postgresql"; o.DependencyTarget = "db:5432"; })).Should().Equal("sql");

        // Search covers identifiers, statements, and wildcard characters literally.
        (await Find(o => o.Query = "SELECT * FROM products")).Should().Equal("sql");
        (await Find(o => o.Query = "100%")).Should().Equal("failed");
        (await Find(o => o.Query = "[a-z]_x")).Should().Equal("sql");
        (await Find(o => o.Query = "TRACE-ORDER")).Should().HaveCount(5);
        (await Find(o => o.Query = "' OR 1=1 --")).Should().BeEmpty();

        (await Find(o => { o.IncludeChildSpans = true; o.SortBy = "duration"; })).Should().StartWith("order");
        (await Find(o => { o.IncludeChildSpans = true; o.SortBy = "duration"; o.SortDescending = false; })).Should().EndWith("order");
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task TracePagingAndLookup(Store kind)
    {
        await using var fixture = Fixture.Create(kind);
        var store = fixture.Store;
        await store.StoreTracesBatchAsync(Enumerable.Range(0, 25).Select(i => Entry($"page-{i:00}", "orders", Now.AddSeconds(-i), 10 + i)).ToArray(), Ct);

        var second = await store.QueryTracesAsync(new TraceQueryOptions { Page = 2, PageSize = 10 }, Ct);
        (second.TotalCount, second.TotalPages, second.Page).Should().Be((25, 3, 2));
        second.Items.Select(s => s.SpanId).Should().Equal(Enumerable.Range(10, 10).Select(i => $"page-{i:00}"));
        (await store.QueryTracesAsync(new TraceQueryOptions { Page = 9, PageSize = 10 }, Ct)).Items.Should().BeEmpty();

        await store.StoreTracesBatchAsync(CreateTraces(), Ct);
        var spans = await store.GetTraceSpansAsync("trace-order", Ct);
        spans.Select(s => s.SpanId).Should().Equal("order", "sql", "http-out", "publish", "consumer");
        (await store.GetTraceByIdAsync("trace-order", Ct))!.SpanId.Should().Be("order");
        (await store.GetTraceByIdAsync("sql", Ct))!.SqlDetails!.CommandText.Should().Contain("products");
        (await store.GetTraceByIdAsync("missing", Ct)).Should().BeNull();
        (await store.GetTracesInRangeAsync(Now.AddMinutes(-3.5), Now, "orders", cancellationToken: Ct)).Should().HaveCountGreaterThan(4);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task LogFilters(Store kind)
    {
        await using var fixture = Fixture.Create(kind);
        var store = fixture.Store;
        await store.StoreLogsBatchAsync(
        [
            new LogRecord { Id = "l1", TimestampUtc = Now.AddMinutes(-3), Severity = LogSeverity.Information, Category = "Shop.Orders", Message = "Sipariş oluşturuldu İstanbul", ServiceName = "orders", TraceId = "trace-order" },
            new LogRecord { Id = "l2", TimestampUtc = Now.AddMinutes(-2), Severity = LogSeverity.Warning, Category = "Shop.Stock", Message = "Low stock 5%", ServiceName = "orders", CorrelationId = "corr-1" },
            new LogRecord { Id = "l3", TimestampUtc = Now.AddMinutes(-1), Severity = LogSeverity.Error, Category = "Mail", Message = "SMTP failed", ServiceName = "mailer", Exception = new DiagnosticExceptionInfo { Type = "SmtpException", Message = "refused" }, Properties = { ["host"] = "smtp.example" } },
            // Characters that some servers reject must not lose the batch.
            new LogRecord { Id = "l4", TimestampUtc = Now, Severity = LogSeverity.Debug, Category = "Raw", Message = "zero\0byte and half \ud83d surrogate", ServiceName = "orders" }
        ], Ct);

        async Task<string[]> Find(Action<LogQueryOptions> configure)
        {
            var options = new LogQueryOptions { PageSize = 50 };
            configure(options);
            return (await store.QueryLogsAsync(options, Ct)).Items.Select(l => l.Id).ToArray();
        }

        (await Find(_ => { })).Should().Equal("l4", "l3", "l2", "l1");
        (await Find(o => o.Severity = LogSeverity.Warning)).Should().Equal("l2");
        (await Find(o => o.MinSeverity = LogSeverity.Warning)).Should().Equal("l3", "l2");
        (await Find(o => o.OnlyErrors = true)).Should().Equal("l3");
        (await Find(o => o.Category = "shop")).Should().Equal("l2", "l1");
        (await Find(o => o.TraceId = "trace-order")).Should().Equal("l1");
        (await Find(o => o.CorrelationId = "corr-1")).Should().Equal("l2");
        (await Find(o => o.Query = "sipariş")).Should().Equal("l1");
        (await Find(o => o.Query = "5%")).Should().Equal("l2");
        (await Find(o => o.Query = "smtp.example")).Should().Equal("l3");
        (await Find(o => o.AllowedServices = ["mailer"])).Should().Equal("l3");
        (await Find(o => { o.SortBy = "severity"; o.PageSize = 5; })).Should().StartWith("l3");
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task RollupsMetricsAndServiceLinks(Store kind)
    {
        await using var fixture = Fixture.Create(kind);
        var store = fixture.Store;
        await store.StoreTracesBatchAsync(CreateTraces(), Ct);

        var rollups = await ((ISpanRollupStore)store).QuerySpanRollupsAsync(new SpanRollupQuery { FromUtc = Now.AddMinutes(-15), ToUtc = Now.AddMinutes(1) }, Ct);
        rollups.Sum(r => r.Count).Should().Be(7);
        rollups.Where(r => r.IsEntry).Sum(r => r.Count).Should().Be(3);
        rollups.Where(r => r.IsEntry).Sum(r => r.ErrorCount).Should().Be(1);
        var sql = rollups.Single(r => r.DependencySystem == "postgresql");
        (sql.Name, sql.DependencyTarget, sql.DependencyName, sql.SumDurationMs).Should().Be(("SELECT products", "db:5432", "shop", 20.0));
        sql.Histogram.Count.Should().Be(1);

        // Later spans of the same bucket replace the row instead of adding a second one.
        await store.StoreTracesBatchAsync([Entry("late", "orders", Now.AddMinutes(-3), 40)], Ct);
        rollups = await ((ISpanRollupStore)store).QuerySpanRollupsAsync(new SpanRollupQuery { FromUtc = Now.AddMinutes(-15), ToUtc = Now.AddMinutes(1), AllowedServices = ["orders"] }, Ct);
        rollups.Where(r => r.IsEntry).Sum(r => r.Count).Should().Be(3);
        rollups.Select(r => r.Id).Should().OnlyHaveUniqueItems();

        var links = await ((IServiceLinkStore)store).GetServiceLinksAsync(Now.AddMinutes(-15), Now.AddMinutes(1), Ct);
        links.Should().ContainSingle();
        (links[0].CallerService, links[0].CalleeService, links[0].CallerKind).Should().Be(("orders", "mailer", TelemetrySpanKind.Producer));

        await store.StoreMetricsBatchAsync(Enumerable.Range(0, 5).Select(i => new MetricPoint { Name = i % 2 == 0 ? "cpu" : "memory", Value = i, TimestampUtc = Now.AddSeconds(-i), ServiceName = "orders" }).ToArray(), Ct);
        (await store.GetMetricNamesAsync(Ct)).Should().Equal("cpu", "memory");
        (await store.QueryMetricsAsync(new MetricQueryOptions { Name = "cpu" }, Ct)).Select(m => m.Value).Should().Equal(4, 2, 0);

        await store.StoreRuntimeSnapshotsBatchAsync(Enumerable.Range(0, 40).Select(i => new RuntimeMetricsSnapshot { TimestampUtc = Now.AddSeconds(-i), ServiceName = "orders", CpuUsagePercent = i }).ToArray(), Ct);
        var sampled = await store.GetRuntimeSnapshotsAsync(Now.AddMinutes(-5), Now, limit: 10, cancellationToken: Ct);
        sampled.Should().HaveCount(10).And.BeInAscendingOrder(s => s.TimestampUtc);
        (sampled[^1].TimestampUtc - sampled[0].TimestampUtc).Should().BeGreaterThan(TimeSpan.FromSeconds(30), "sampling must cover the whole range");
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task AlertsRetentionAndStatistics(Store kind)
    {
        await using var fixture = Fixture.Create(kind);
        var store = fixture.Store;
        await store.StoreAlertAsync(new DiagnosticAlert { Id = "a1", RuleId = "slow", RuleName = "Slow", Severity = AlertSeverity.Warning, ServiceName = "orders", TimestampUtc = Now.AddMinutes(-5) }, Ct);
        await store.StoreAlertAsync(new DiagnosticAlert { Id = "a2", RuleId = "errors", RuleName = "Errors", Severity = AlertSeverity.Critical, ServiceName = "mailer", TimestampUtc = Now }, Ct);
        (await store.UpdateAlertStateAsync("a1", AlertState.Acknowledged, "ops", Ct)).Should().BeTrue();
        (await store.UpdateAlertStateAsync("missing", AlertState.Resolved, cancellationToken: Ct)).Should().BeFalse();

        (await store.QueryAlertsAsync(new AlertQueryOptions(), Ct)).Select(a => a.Id).Should().Equal("a2", "a1");
        var acknowledged = await store.QueryAlertsAsync(new AlertQueryOptions { State = AlertState.Acknowledged }, Ct);
        acknowledged.Should().ContainSingle().Which.AcknowledgedBy.Should().Be("ops");
        (await store.QueryAlertsAsync(new AlertQueryOptions { ServiceName = "mailer" }, Ct)).Select(a => a.Id).Should().Equal("a2");

        await store.StoreTracesBatchAsync([Entry("old", "orders", Now.AddDays(-20), 5), Entry("new", "orders", Now, 5)], Ct);
        await store.PurgeExpiredAsync(new RetentionPolicy { Traces = TimeSpan.FromDays(7) }, Ct);
        (await store.QueryTracesAsync(new TraceQueryOptions(), Ct)).Items.Select(s => s.SpanId).Should().Equal("new");

        (await store.GetStorageStatsAsync(Ct)).ProviderName.Should().NotBeEmpty();
        await store.ClearAsync(Ct);
        (await store.QueryTracesAsync(new TraceQueryOptions(), Ct)).TotalCount.Should().Be(0);
    }

    [Theory, MemberData(nameof(CatalogStores))]
    public async Task Catalog(Store kind)
    {
        await using var fixture = Fixture.Create(kind);
        var store = fixture.Store;

        var defaults = await store.GetDashboardsAsync(Ct);
        defaults.Should().NotBeEmpty();
        await store.SaveDashboardAsync(new DashboardDefinition { Id = "mine", Name = "Günlük durum", SortOrder = -1 }, Ct);
        (await store.GetDashboardsAsync(Ct))[0].Name.Should().Be("Günlük durum");
        (await store.GetDashboardByIdAsync("mine", Ct)).Should().NotBeNull();
        (await store.DeleteDashboardAsync("mine", Ct)).Should().BeTrue();
        (await store.GetDashboardByIdAsync("mine", Ct)).Should().BeNull();

        var users = (IRuntimeLensUserStore)store;
        await users.SaveUserAsync(new DashboardUser { Id = "root", Username = "admin", IsRoot = true, IsActive = true, PasswordHash = "hash", PasswordSalt = "salt" }, Ct);
        await users.SaveUserAsync(new DashboardUser { Id = "u1", Username = "Ayse", IsActive = true, AllServicesAccess = false, AllowedServices = ["orders", "Orders", " mailer "] }, Ct);
        var user = await users.GetUserByUsernameAsync("AYSE", Ct);
        user!.AllowedServices.Should().Equal("mailer", "orders");
        (await users.GetUserByUsernameAsync("admin", Ct))!.PasswordHash.Should().Be("hash");
        (await users.DeleteUserAsync("root", Ct)).Should().BeFalse("the root user is protected");
        (await users.DeleteUserAsync("u1", Ct)).Should().BeTrue();
        (await users.GetUsersAsync(Ct)).Should().ContainSingle();

        await users.StoreAuditEntryAsync(new DashboardAuditEntry { Username = "admin", Action = "login", Details = "ok", Success = true }, Ct);
        await users.StoreAuditEntryAsync(new DashboardAuditEntry { Username = "admin", Action = "user.delete", Target = "Ayse", Success = false }, Ct);
        var audit = await users.QueryAuditEntriesAsync(new AuditQueryOptions { Query = "ayse" }, Ct);
        audit.Items.Should().ContainSingle().Which.Success.Should().BeFalse();

        var settings = (INotificationConfigStore)store;
        (await settings.GetNotificationSettingsAsync(Ct)).Should().BeNull();
        await settings.SaveNotificationSettingsAsync(new AlertNotificationSettings(), Ct);
        (await settings.GetNotificationSettingsAsync(Ct)).Should().NotBeNull();
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task RuntimeSamples_ShouldCoverEveryInstance(Store kind)
    {
        await using var fixture = Fixture.Create(kind);
        // Two instances report in turns. Taking every second row of all would show only one of them.
        await fixture.Store.StoreRuntimeSnapshotsBatchAsync(Enumerable.Range(0, 80).Select(i => new RuntimeMetricsSnapshot
        {
            TimestampUtc = Now.AddSeconds(-i), ServiceName = "orders", InstanceId = "node-" + (i % 2), CpuUsagePercent = i
        }).ToArray(), Ct);

        var sampled = await fixture.Store.GetRuntimeSnapshotsAsync(Now.AddMinutes(-5), Now, limit: 40, cancellationToken: Ct);
        sampled.Count.Should().BeLessThanOrEqualTo(40);
        sampled.GroupBy(s => s.InstanceId).Should().HaveCount(2).And.OnlyContain(g => g.Count() >= 15);
    }

    [Theory, MemberData(nameof(SharedStores))]
    public async Task ConcurrentProcesses_ShouldCountEverySpanOnce(Store kind)
    {
        await using var fixture = Fixture.Create(kind);
        // Several collectors start against an empty database, and a sender that got no answer repeats its batch at another one.
        await using var second = fixture.OpenAnother();
        await using var third = fixture.OpenAnother();
        var stores = new[] { fixture.Store, second.Store, third.Store };
        await Task.WhenAll(stores.Select(s => s.StoreTracesBatchAsync(CreateTraces(), Ct).AsTask()));
        await Task.WhenAll(Enumerable.Range(0, 30).Select(i => stores[i % 3].StoreTracesBatchAsync([Entry("shared-" + (i / 3), "orders", Now.AddMinutes(-3), 10)], Ct).AsTask()));

        (await fixture.Store.QueryTracesAsync(new TraceQueryOptions { IncludeChildSpans = true, PageSize = 100 }, Ct)).TotalCount.Should().Be(17);

        var total = 0L;
        for (var i = 0; i < 40 && total < 17; i++)
        {
            // Every process writes its own rows within a few seconds.
            foreach (var store in stores) await store.StoreTracesBatchAsync([Entry("shared-0", "orders", Now.AddMinutes(-3), 10)], Ct);
            var rollups = await ((ISpanRollupStore)fixture.Store).QuerySpanRollupsAsync(new SpanRollupQuery { FromUtc = Now.AddMinutes(-15), ToUtc = Now.AddMinutes(1) }, Ct);
            total = rollups.Sum(r => r.Count);
            if (total < 17) await Task.Delay(250, Ct);
        }
        total.Should().Be(17);
    }

    [Theory, MemberData(nameof(SharedStores))]
    public async Task Lease_ShouldBelongToOneProcessAtATime(Store kind)
    {
        await using var fixture = Fixture.Create(kind);
        await using var second = fixture.OpenAnother();
        var stores = new[] { (ILeaseStore)fixture.Store, (ILeaseStore)second.Store };

        async Task<bool> Acquire(int store, string owner, double seconds, string name = "alerts:production:orders")
            => await stores[store].TryAcquireLeaseAsync(name, owner, TimeSpan.FromSeconds(seconds), Ct);

        var race = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Acquire(i % 2, "owner-" + i, 60, "race")));
        race.Count(won => won).Should().Be(1);

        (await Acquire(0, "a", 60)).Should().BeTrue();
        (await Acquire(1, "b", 60)).Should().BeFalse();
        (await Acquire(1, "b", 60, "alerts:staging:orders")).Should().BeTrue("another service has its own lease");
        (await Acquire(0, "a", 0.2)).Should().BeTrue("the owner may extend and shorten it");
        await Task.Delay(400, Ct);
        (await Acquire(1, "b", 60)).Should().BeTrue("the previous owner has stopped");
        (await Acquire(0, "a", 60)).Should().BeFalse();
        (await Acquire(0, "a", 60, new string('ü', 2000))).Should().BeTrue("long service names are shortened");
    }

    [Fact]
    public async Task UnreachableServer_ShouldFailFastAfterTheFirstAttempt()
    {
        await using var store = new PostgreSqlStorageProvider("Host=127.0.0.1;Port=1;Username=x;Password=x;Timeout=2");
        Func<Task> act = async () => await store.QueryTracesAsync(new TraceQueryOptions(), Ct);
        await act.Should().ThrowAsync<Exception>();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not available*");
    }

    [Fact]
    public void Identifiers_ShouldRejectSqlFragments()
    {
        Action act = () => _ = new PostgreSqlStorageProvider(new PostgreSqlStorageOptions { ConnectionString = "Host=x", TablePrefix = "x; DROP TABLE y; --" });
        act.Should().Throw<ArgumentException>();
    }

    private static TraceSnapshot Entry(string id, string service, DateTime start, double durationMs) => new()
    {
        TraceId = "trace-" + id, SpanId = id, OperationName = "GET /orders/1", Endpoint = "GET /orders/{id}", Category = TelemetryCategories.Http, Kind = TelemetrySpanKind.Server, IsEntry = true,
        ServiceName = service, Environment = "production", InstanceId = "node-1", StartTimestampUtc = start, DurationMs = durationMs, HttpStatusCode = 200
    };

    /// <summary>One order request that queries a database, calls another API, and publishes a message handled by the mailer.</summary>
    private static TraceSnapshot[] CreateTraces()
    {
        var start = Now.AddMinutes(-3);
        TraceSnapshot Child(string id, string category, TelemetrySpanKind kind, int offsetMs, double durationMs) => new()
        {
            TraceId = "trace-order", SpanId = id, ParentSpanId = "order", OperationName = id, Category = category, Kind = kind, ServiceName = "orders", Environment = "production",
            InstanceId = "node-1", StartTimestampUtc = start.AddMilliseconds(offsetMs), DurationMs = durationMs
        };

        var sql = Child("sql", TelemetryCategories.Sql, TelemetrySpanKind.Client, 10, 20);
        sql.SqlDetails = new SqlDiagnosticInfo { CommandText = "SELECT * FROM products WHERE code LIKE '[a-z]_x'", Provider = "Npgsql", Database = "shop", DataSource = "db:5432", DurationMs = 20, IsSuccess = true };
        var http = Child("http-out", TelemetryCategories.HttpClient, TelemetrySpanKind.Client, 40, 60);
        http.HttpDetails = new HttpDiagnosticInfo { Method = "GET", Url = "https://rates.example/eur", Host = "rates.example", StatusCode = 200, IsOutgoing = true, DurationMs = 60 };
        var publish = Child("publish", TelemetryCategories.Messaging, TelemetrySpanKind.Producer, 110, 5);
        publish.MessagingDetails = new MessagingDiagnosticInfo { System = "rabbitmq", Operation = "publish", Destination = "mails", Server = "mq:5672" };

        var failed = Entry("failed", "orders", Now.AddMinutes(-2), 15);
        failed.TraceId = "trace-failed";
        failed.Environment = "staging";
        failed.Endpoint = "POST /orders";
        failed.OperationName = "POST /orders";
        failed.HttpStatusCode = 500;
        failed.Exception = new DiagnosticExceptionInfo { Type = "InvalidOperationException", Message = "Discount above 100% is not allowed" };

        return
        [
            Entry("order", "orders", start, 250), sql, http, publish, failed,
            new TraceSnapshot
            {
                TraceId = "trace-order", SpanId = "consumer", ParentSpanId = "publish", OperationName = "mails process", Category = TelemetryCategories.Messaging, Kind = TelemetrySpanKind.Consumer, IsEntry = true,
                ServiceName = "mailer", Environment = "production", InstanceId = "node-2", StartTimestampUtc = Now.AddMinutes(-1), DurationMs = 30,
                MessagingDetails = new MessagingDiagnosticInfo { System = "rabbitmq", Operation = "process", Destination = "mails", Server = "mq:5672" }
            },
            // Cache lookup without a parent, for example from a background timer.
            new TraceSnapshot
            {
                TraceId = "trace-cache", SpanId = "cache", OperationName = "REDIS GET", Category = TelemetryCategories.Redis, Kind = TelemetrySpanKind.Client, IsEntry = false, ServiceName = "orders", Environment = "production",
                InstanceId = "node-1", StartTimestampUtc = Now.AddMinutes(-4), DurationMs = 1, RedisDetails = new RedisDiagnosticInfo { Command = "GET", Endpoint = "cache:6379", IsSuccess = true }
            }
        ];
    }

    private sealed class Fixture(IRuntimeLensStore store, Func<Task> cleanup, Func<IRuntimeLensStore>? open = null) : IAsyncDisposable
    {
        public IRuntimeLensStore Store { get; } = store;

        /// <summary>Opens the same database the way a second process does.</summary>
        public Fixture OpenAnother() => new(open!(), () => Task.CompletedTask);

        public async ValueTask DisposeAsync()
        {
            if (Store is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
            else (Store as IDisposable)?.Dispose();
            await cleanup();
        }

        public static Fixture Create(Store kind)
        {
            // A prefix per test isolates concurrent runs that share a database.
            var prefix = "t" + Guid.NewGuid().ToString("N")[..10] + "_";
            switch (kind)
            {
                case StorageContractTests.Store.InMemory:
                    return new Fixture(new InMemoryStorageProvider(new StorageOptions()), () => Task.CompletedTask);
                case StorageContractTests.Store.PostgreSql:
                {
                    var connectionString = Require("RUNTIMELENS_TEST_POSTGRES");
                    PostgreSqlStorageProvider Open() => new(new PostgreSqlStorageOptions { ConnectionString = connectionString, TablePrefix = prefix });
                    return new Fixture(Open(), () => DropAsync(new NpgsqlConnection(connectionString), prefix, "SELECT tablename FROM pg_tables", "DROP TABLE {0}"), Open);
                }
                case StorageContractTests.Store.SqlServer:
                {
                    var connectionString = Require("RUNTIMELENS_TEST_SQLSERVER");
                    SqlServerStorageProvider Open() => new(new SqlServerStorageOptions { ConnectionString = connectionString, TablePrefix = prefix });
                    return new Fixture(Open(), () => DropAsync(new SqlConnection(connectionString), prefix, "SELECT name FROM sys.tables", "DROP TABLE [{0}]"), Open);
                }
                case StorageContractTests.Store.Oracle:
                {
                    var connectionString = Require("RUNTIMELENS_TEST_ORACLE");
                    OracleStorageProvider Open() => new(new OracleStorageOptions { ConnectionString = connectionString, TablePrefix = prefix });
                    return new Fixture(Open(), () => DropAsync(new OracleConnection(connectionString), prefix, "SELECT table_name FROM user_tables", "DROP TABLE {0} PURGE"), Open);
                }
                default:
                {
                    var directory = Directory.CreateTempSubdirectory("runtimelens-contract-").FullName;
                    // A file of version 2.0 keeps its table layout, so all queries have to work with both.
                    if (kind == StorageContractTests.Store.SqliteUpgraded) SqliteUpgradeTests.CreateVersion20Schema(Path.Combine(directory, "telemetry.db"));
                    IRuntimeLensStore store = kind == StorageContractTests.Store.JsonLines
                        ? new JsonLinesStorageProvider(new StorageOptions { FilePath = Path.Combine(directory, "telemetry.jsonl") })
                        : new SqliteStorageProvider(new SqliteStorageOptions { FilePath = Path.Combine(directory, "telemetry.db"), EnableTimePartitioning = kind == StorageContractTests.Store.Sqlite });
                    return new Fixture(store, () =>
                    {
                        Directory.Delete(directory, recursive: true);
                        return Task.CompletedTask;
                    });
                }
            }
        }

        private static string Require(string variable)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            Assert.SkipWhen(string.IsNullOrEmpty(value), variable + " is not set.");
            return value!;
        }

        private static async Task DropAsync(DbConnection connection, string prefix, string listSql, string dropFormat)
        {
            await using var _ = connection;
            await connection.OpenAsync(CancellationToken.None);
            var tables = new List<string>();
            await using (var list = connection.CreateCommand())
            {
                list.CommandText = listSql;
                await using var reader = await list.ExecuteReaderAsync(CancellationToken.None);
                while (await reader.ReadAsync(CancellationToken.None)) tables.Add(reader.GetString(0));
            }
            foreach (var table in tables.Where(t => t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                await using var drop = connection.CreateCommand();
                drop.CommandText = string.Format(System.Globalization.CultureInfo.InvariantCulture, dropFormat, table);
                await drop.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
    }
}
