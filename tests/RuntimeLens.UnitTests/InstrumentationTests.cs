using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using AwesomeAssertions;
using Confluent.Kafka;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Trace;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Collectors;
using RuntimeLens.Data;
using RuntimeLens.Integrations.EntityFrameworkCore;
using RuntimeLens.Integrations.Kafka;
using RuntimeLens.Integrations.Redis;
using RuntimeLens.OpenTelemetry;
using RuntimeLens.Options;
using StackExchange.Redis;
using Xunit;

namespace RuntimeLens.UnitTests;

/// <summary>
/// Verifies what the automatic collectors and integration packages record: once, below the right parent, and with a usable
/// dependency identity.
/// </summary>
public sealed class InstrumentationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RuntimeLensEngine CreateEngine(Action<RuntimeLensOptions>? configure = null)
    {
        var options = new RuntimeLensOptions { ServiceName = "tests" };
        options.Pipeline.FlushIntervalMs = 50;
        configure?.Invoke(options);
        return new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(options));
    }

    private static async Task<IReadOnlyList<TraceSnapshot>> GetSpansAsync(RuntimeLensEngine engine)
    {
        await engine.FlushAsync(TimeSpan.FromSeconds(10), Ct);
        return await engine.Storage.GetTracesAsync(500, cancellationToken: Ct);
    }

    [Fact]
    public async Task HttpClient_ShouldBeRecordedOnceWithItsOwnCategoryBelowTheActiveScope()
    {
        using var server = new LoopbackHttpServer();
        await using var engine = CreateEngine();
        using var listener = new DiagnosticSourceListener(engine);
        listener.Subscribe();
        using var client = new HttpClient();

        string scopeSpanId, scopeTraceId;
        using (var scope = engine.StartScope("Checkout", "Business"))
        {
            scopeSpanId = scope.SpanId;
            scopeTraceId = scope.TraceId;
            (await client.GetAsync(server.Url + "orders/42?token=secret", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        await client.GetAsync(server.Url + "without-scope", Ct);

        var spans = await GetSpansAsync(engine);
        var outbound = spans.Where(s => s.HttpDetails is { IsOutgoing: true } http && http.Url.StartsWith(server.Url)).ToList();
        outbound.Should().HaveCount(2);
        outbound.Should().OnlyContain(s => s.Category == TelemetryCategories.HttpClient && s.Kind == TelemetrySpanKind.Client && s.HttpStatusCode == 200);

        var child = outbound.Single(s => s.HttpDetails!.Url.Contains("orders/42"));
        child.TraceId.Should().Be(scopeTraceId);
        child.ParentSpanId.Should().Be(scopeSpanId);
        child.Dependency.Should().NotBeNull();
        child.Dependency!.Type.Should().Be(DependencyTypes.Http);
        child.Dependency.Operation.Should().Be("GET /orders/{id}");
        child.HttpDetails!.Url.Should().NotContain("secret");

        // The propagated identifier must be the identifier of the recorded span, otherwise services cannot be linked.
        server.TraceParents.Should().Contain(header => header.Contains(child.TraceId) && header.Contains(child.SpanId));
    }

    [Fact]
    public async Task HttpClient_ShouldRecordConnectionFailures()
    {
        await using var engine = CreateEngine();
        using var listener = new DiagnosticSourceListener(engine);
        listener.Subscribe();
        using var client = new HttpClient();

        int closedPort;
        using (var probe = new LoopbackHttpServer()) closedPort = probe.Port;
        Func<Task> act = () => client.GetAsync($"http://127.0.0.1:{closedPort}/unreachable", Ct);
        await act.Should().ThrowAsync<HttpRequestException>();

        var spans = await GetSpansAsync(engine);
        var failed = spans.Should().ContainSingle(s => s.HttpDetails != null && s.HttpDetails.Url.Contains("/unreachable")).Subject;
        failed.IsError().Should().BeTrue();
        failed.Exception!.Type.Should().Contain(nameof(HttpRequestException));
        failed.HttpDetails!.ErrorMessage.Should().NotBeEmpty();
    }

    private sealed class Item
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class ItemContext(DbContextOptions<ItemContext> options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();
    }

    private sealed class OtherInterceptor : DbCommandInterceptor;

    [Fact]
    public async Task EfCore_ShouldNotDuplicateCommandsWhenSeveralInterceptorsAreRegistered()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        await using var engine = CreateEngine();
        using var listener = new DiagnosticSourceListener(engine);
        listener.Subscribe();

        var options = new DbContextOptionsBuilder<ItemContext>()
            .UseSqlite(connection)
            .AddInterceptors(new OtherInterceptor())
            .AddRuntimeLensInterceptors(engine)
            .Options;

        // The listener observes the whole process, so commands of tests running in parallel are told apart by their trace.
        string traceId;
        using (var scope = engine.StartScope("ef-core-test"))
        {
            traceId = scope.TraceId;
            await using var db = new ItemContext(options);
            await db.Database.EnsureCreatedAsync(Ct);
            db.Items.Add(new Item { Name = "a" });
            await db.SaveChangesAsync(Ct);
            _ = db.Items.Count();
            await db.Items.CountAsync(Ct);
        }

        var spans = (await GetSpansAsync(engine)).Where(s => s.TraceId == traceId && s.SqlDetails is { IsTransaction: false }).ToList();
        spans.Where(s => s.SqlDetails!.CommandText.Contains("INSERT INTO")).Should().HaveCount(1);
        spans.Where(s => s.SqlDetails!.CommandText.Contains("COUNT(*)") && s.SqlDetails.CommandText.Contains("\"Items\"")).Should().HaveCount(2);
        spans.Should().OnlyContain(s => s.Dependency!.System == "sqlite");
    }

    [Fact]
    public async Task EfCore_WithoutInterceptors_ShouldBeRecordedByTheBuiltInListener()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        await using var engine = CreateEngine();
        using var listener = new DiagnosticSourceListener(engine);
        listener.Subscribe();

        await using var db = new ItemContext(new DbContextOptionsBuilder<ItemContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(Ct);
        await db.Items.CountAsync(Ct);
        Func<Task> act = () => db.Database.ExecuteSqlRawAsync("DELETE FROM missing_table", Ct);
        await act.Should().ThrowAsync<SqliteException>();

        var spans = await GetSpansAsync(engine);
        spans.Should().ContainSingle(s => s.Dependency!.Operation == "SELECT Items");
        spans.Should().ContainSingle(s => s.Dependency!.Operation == "DELETE missing_table" && s.IsError());
    }

    [Fact]
    public async Task InstrumentedDbConnection_ShouldRecordCommandsFailuresAndTransactions()
    {
        await using var engine = CreateEngine();
        await using var connection = new SqliteConnection("Data Source=:memory:").WithRuntimeLens(engine);
        await connection.OpenAsync(Ct);
        connection.WithRuntimeLens(engine).Should().BeSameAs(connection);

        async Task<int> ExecuteAsync(string sql, DbTransaction? transaction = null)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = transaction;
            return await command.ExecuteNonQueryAsync(Ct);
        }

        await ExecuteAsync("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT)");
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            transaction.Connection.Should().BeSameAs(connection);
            await ExecuteAsync("INSERT INTO customers (name) VALUES ('top-secret')", transaction);
            await transaction.CommitAsync(Ct);
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM customers";
            await using var reader = await command.ExecuteReaderAsync(Ct);
            (await reader.ReadAsync(Ct)).Should().BeTrue();
        }

        Func<Task> act = () => ExecuteAsync("UPDATE missing SET a = 1");
        await act.Should().ThrowAsync<SqliteException>();

        var spans = await GetSpansAsync(engine);
        spans.Select(s => s.Dependency!.Operation).Should().BeEquivalentTo("CREATE TABLE", "INSERT customers", "SELECT customers", "UPDATE missing");
        spans.Should().OnlyContain(s => s.Dependency!.System == "sqlite" && s.Category == TelemetryCategories.Sql);
        spans.Should().NotContain(s => s.SqlDetails!.CommandText.Contains("top-secret"));
        spans.Single(s => s.IsError()).Dependency!.Operation.Should().Be("UPDATE missing");
    }

    [Fact]
    public async Task ClientLibraryActivities_ShouldMapToDependencies()
    {
        await using var engine = CreateEngine();
        using var listener = new DiagnosticSourceListener(engine);
        listener.Subscribe();

        using var npgsql = new ActivitySource("Npgsql");
        using var rabbit = new ActivitySource("RabbitMQ.Client.Publisher");
        using var elastic = new ActivitySource("Elastic.Transport");

        using (engine.StartScope("Import", "Business"))
        {
            using (var activity = npgsql.StartActivity("shop", ActivityKind.Client))
            {
                activity.Should().NotBeNull();
                activity!.SetTag("db.system.name", "postgresql").SetTag("db.namespace", "shop").SetTag("db.query.text", "SELECT * FROM products WHERE id = 1")
                    .SetTag("server.address", "db.internal").SetTag("server.port", 5432);
            }
            using (var activity = rabbit.StartActivity("orders publish", ActivityKind.Producer))
            {
                activity!.SetTag("messaging.system", "rabbitmq").SetTag("messaging.destination.name", "amq.default").SetTag("messaging.rabbitmq.destination.routing_key", "orders")
                    .SetTag("server.address", "mq.internal").SetTag("server.port", 5672);
            }
            using (var activity = elastic.StartActivity("search", ActivityKind.Client))
            {
                activity!.SetTag("db.system.name", "elasticsearch").SetTag("db.operation.name", "search").SetTag("db.collection.name", "logs").SetTag("url.full", "http://es.internal:9200/logs/_search");
            }
        }

        var spans = await GetSpansAsync(engine);
        var root = spans.Single(s => s.OperationName == "Import");
        spans.Where(s => s != root).Should().HaveCount(3).And.OnlyContain(s => s.ParentSpanId == root.SpanId && s.TraceId == root.TraceId);

        var sql = spans.Single(s => s.Category == TelemetryCategories.Sql);
        (sql.Dependency!.System, sql.Dependency.Target, sql.Dependency.Name, sql.Dependency.Operation).Should().Be(("postgresql", "db.internal:5432", "shop", "SELECT products"));
        var message = spans.Single(s => s.Category == TelemetryCategories.Messaging);
        (message.Kind, message.Dependency!.System, message.Dependency.Name).Should().Be((TelemetrySpanKind.Producer, "rabbitmq", "orders"));
        var search = spans.Single(s => s.Category == TelemetryCategories.Search);
        (search.Dependency!.System, search.Dependency.Target, search.Dependency.Name).Should().Be(("elasticsearch", "es.internal:9200", "logs"));
    }

    [Fact]
    public async Task SeveralEngines_ShouldOnlyRecordTheOperationsOfTheirOwnTraces()
    {
        using var server = new LoopbackHttpServer();
        await using var first = CreateEngine();
        await using var second = CreateEngine();
        using var firstListener = new DiagnosticSourceListener(first);
        using var secondListener = new DiagnosticSourceListener(second);
        firstListener.Subscribe();
        secondListener.Subscribe();
        using var client = new HttpClient();
        using var npgsql = new ActivitySource("Npgsql");

        foreach (var engine in new[] { first, second })
        {
            using var scope = engine.StartScope("Checkout", "Business");
            await client.GetStringAsync(server.Url, Ct);
            using var query = npgsql.StartActivity("shop", ActivityKind.Client);
            query!.SetTag("db.system.name", "postgresql").SetTag("db.query.text", "SELECT 1 FROM products");
        }

        foreach (var engine in new[] { first, second })
        {
            var spans = await GetSpansAsync(engine);
            var root = spans.Single(s => s.OperationName == "Checkout");
            spans.Where(s => s.TraceId == root.TraceId).Select(s => s.Category).Should().BeEquivalentTo("Business", TelemetryCategories.HttpClient, TelemetryCategories.Sql);
            spans.Where(s => s.HttpDetails is { IsOutgoing: true }).Should().ContainSingle();
        }
    }

    [Fact]
    public async Task OpenTelemetryBridge_ShouldNotDuplicateActivitiesOfTheBuiltInListener()
    {
        await using var engine = CreateEngine();
        using var npgsql = new ActivitySource("Npgsql");
        using var custom = new ActivitySource("Billing");

        using var provider = Sdk.CreateTracerProviderBuilder().AddSource("Npgsql").AddSource("Billing").AddRuntimeLensInstrumentation(engine).Build();
        using var listener = new DiagnosticSourceListener(engine);
        listener.Subscribe();

        using (var outer = custom.StartActivity("Invoice"))
        using (var query = npgsql.StartActivity("billing", ActivityKind.Client))
        {
            query!.SetTag("db.system.name", "postgresql").SetTag("db.query.text", "SELECT 1 FROM invoices");
        }

        var spans = await GetSpansAsync(engine);
        spans.Should().HaveCount(2);
        var invoice = spans.Single(s => s.OperationName == "Invoice");
        spans.Single(s => s.Category == TelemetryCategories.Sql).ParentSpanId.Should().Be(invoice.SpanId);
    }

    [Fact]
    public async Task Kafka_ShouldLinkProducerAndConsumerAndCoverTheHandler()
    {
        await using var engine = CreateEngine();
        var transport = new KafkaTransport();
        using var producer = transport.CreateProducer().WithRuntimeLens(engine, new KafkaInstrumentationOptions { BootstrapServers = "broker:9092" });
        using var consumer = transport.CreateConsumer().WithRuntimeLens(engine, new KafkaInstrumentationOptions { BootstrapServers = "broker:9092", ConsumerGroup = "mailer" });

        using (engine.StartScope("PlaceOrder", "Business"))
        {
            await producer.ProduceAsync("orders", new Message<string, string> { Key = "42", Value = "payload" }, Ct);
        }

        // Handling happens in a different flow, as in a real worker.
        await Task.Run(() =>
        {
            consumer.Consume(Ct).Message.Value.Should().Be("payload");
            using (engine.StartScope("SendMail", "Business")) { }
            consumer.Commit();
        }, Ct);

        transport.Fail = true;
        Func<Task> act = () => producer.ProduceAsync("orders", new Message<string, string> { Key = "43", Value = "x" }, Ct);
        await act.Should().ThrowAsync<ProduceException<string, string>>();

        var spans = await GetSpansAsync(engine);
        var order = spans.Single(s => s.OperationName == "PlaceOrder");
        var published = spans.Single(s => s.Kind == TelemetrySpanKind.Producer && !s.IsError());
        published.ParentSpanId.Should().Be(order.SpanId);
        published.MessagingDetails!.RoutingKey.Should().Be("42");

        var consumed = spans.Single(s => s.Kind == TelemetrySpanKind.Consumer);
        (consumed.TraceId, consumed.ParentSpanId, consumed.IsEntrySpan()).Should().Be((order.TraceId, published.SpanId, true));
        consumed.MessagingDetails!.ConsumerGroup.Should().Be("mailer");
        spans.Single(s => s.OperationName == "SendMail").ParentSpanId.Should().Be(consumed.SpanId);
        spans.Should().ContainSingle(s => s.Kind == TelemetrySpanKind.Producer && s.IsError());
        spans.Where(s => s.MessagingDetails != null).Should().OnlyContain(s => s.Dependency!.System == "kafka" && s.Dependency.Name == "orders" && s.Dependency.Target == "broker:9092");
    }

    [Fact]
    public async Task ConsumerScope_ShouldContinueTheProducerTrace()
    {
        await using var engine = CreateEngine();
        const string traceId = "0af7651916cd43dd8448eb211c80319c", parentId = "b7ad6b7169203331";

        using (engine.StartConsumerScope("aws_sqs", "invoices", $"00-{traceId}-{parentId}-01", messageId: "m-1")) { }
        using (engine.StartConsumerScope("aws_sqs", "invoices", "not-a-trace-parent")) { }

        var spans = await GetSpansAsync(engine);
        spans.Should().HaveCount(2).And.OnlyContain(s => s.Kind == TelemetrySpanKind.Consumer && s.IsEntrySpan());
        spans.Should().ContainSingle(s => s.TraceId == traceId && s.ParentSpanId == parentId && s.MessagingDetails != null && s.MessagingDetails.MessageId == "m-1");
        spans.Should().ContainSingle(s => s.TraceId != traceId && s.ParentSpanId == string.Empty);
    }

    /// <summary>
    /// Requires a server: set RUNTIMELENS_TEST_REDIS, for example to <c>localhost:6379</c>.
    /// </summary>
    [Fact]
    public async Task RedisProfiler_ShouldRecordCommandsOfAnyCallerBelowTheActiveScope()
    {
        var configuration = Environment.GetEnvironmentVariable("RUNTIMELENS_TEST_REDIS");
        Assert.SkipWhen(string.IsNullOrEmpty(configuration), "RUNTIMELENS_TEST_REDIS is not set.");

        await using var engine = CreateEngine();
        using var profiler = new RuntimeLensRedisProfiler(engine);
        await using var multiplexer = await ConnectionMultiplexer.ConnectAsync(configuration!);
        profiler.Attach(multiplexer);
        var database = multiplexer.GetDatabase();
        var key = "runtimelens:test:" + Guid.NewGuid().ToString("N");

        using (engine.StartScope("ReadCart", "Business"))
        {
            await database.StringSetAsync(key, "1", TimeSpan.FromSeconds(30));
            await database.StringGetAsync(key);
            await database.WithRuntimeLens(engine).KeyDeleteAsync(key);
        }
        await database.KeyExistsAsync(key);
        profiler.Flush();

        var spans = await GetSpansAsync(engine);
        var root = spans.Single(s => s.OperationName == "ReadCart");
        // The client library chooses between SET and SETEX depending on the server version.
        spans.Where(s => s.ParentSpanId == root.SpanId).Select(s => s.RedisDetails!.Command.Replace("SETEX", "SET")).Should().BeEquivalentTo("SET", "GET", "DEL");
        root.CallTree.Children.Should().HaveCount(3);
        spans.Should().ContainSingle(s => s.RedisDetails != null && s.RedisDetails.Command == "EXISTS" && s.TraceId != root.TraceId);
        spans.Where(s => s.RedisDetails != null).Should().OnlyContain(s => s.Dependency!.System == "redis" && s.Dependency.Target.Length > 0);
    }

    private sealed class LoopbackHttpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public LoopbackHttpServer()
        {
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public System.Collections.Concurrent.ConcurrentBag<string> TraceParents { get; } = new();
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public string Url => $"http://127.0.0.1:{Port}/";

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    while (await reader.ReadLineAsync() is { Length: > 0 } line)
                    {
                        if (line.StartsWith("traceparent:", StringComparison.OrdinalIgnoreCase)) TraceParents.Add(line);
                    }
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException or IOException or InvalidOperationException)
            {
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>In-memory broker with a single partition.</summary>
    private sealed class KafkaTransport
    {
        private readonly Queue<Message<string, string>> _messages = new();

        public bool Fail { get; set; }

        public IProducer<string, string> CreateProducer() => Stub<IProducer<string, string>>.Create((method, args) =>
        {
            if (method != nameof(IProducer<string, string>.ProduceAsync)) return null;
            var message = (Message<string, string>)args[1]!;
            if (Fail)
            {
                return Task.FromException<DeliveryResult<string, string>>(new ProduceException<string, string>(new Error(ErrorCode.Local_MsgTimedOut), new DeliveryResult<string, string>()));
            }
            _messages.Enqueue(message);
            return Task.FromResult(new DeliveryResult<string, string> { Topic = (string)args[0]!, Partition = 0, Offset = 7, Message = message });
        });

        public IConsumer<string, string> CreateConsumer() => Stub<IConsumer<string, string>>.Create((method, _) => method == nameof(IConsumer<string, string>.Consume)
            ? new ConsumeResult<string, string> { Topic = "orders", Partition = 0, Offset = 7, Message = _messages.Dequeue() }
            : null);
    }

    public class Stub<T> : DispatchProxy where T : class
    {
        private Func<string, object?[], object?> _handler = static (_, _) => null;

        public static T Create(Func<string, object?[], object?> handler)
        {
            var proxy = Create<T, Stub<T>>();
            ((Stub<T>)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _handler(targetMethod!.Name, args ?? []);
    }
}
