using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Storage.SQLite;
using Xunit;

namespace RuntimeLens.UnitTests;

/// <summary>Opens a database file as RuntimeLens 2.0 created it.</summary>
public sealed class SqliteUpgradeTests : IDisposable
{
    private const string Version20Schema = @"
CREATE TABLE traces (
    span_id TEXT PRIMARY KEY, trace_id TEXT NOT NULL, parent_span_id TEXT NOT NULL, service_name TEXT NOT NULL, environment TEXT NOT NULL,
    instance_id TEXT NOT NULL, operation_name TEXT NOT NULL, category TEXT NOT NULL, endpoint TEXT NOT NULL, http_status_code INTEGER NULL,
    start_timestamp_utc TEXT NOT NULL, duration_ms REAL NOT NULL, memory_allocated_bytes INTEGER NOT NULL, gen0 INTEGER NOT NULL, gen1 INTEGER NOT NULL,
    gen2 INTEGER NOT NULL, has_error INTEGER NOT NULL, exception_message TEXT NOT NULL, search_text TEXT NOT NULL DEFAULT '', payload_json BLOB NOT NULL);
CREATE INDEX ix_traces_parent_ts ON traces (parent_span_id, start_timestamp_utc DESC);
CREATE TABLE logs (
    id TEXT PRIMARY KEY, timestamp_utc TEXT NOT NULL, severity INTEGER NOT NULL, category TEXT NOT NULL, event_id INTEGER NOT NULL, service_name TEXT NOT NULL,
    environment TEXT NOT NULL, instance_id TEXT NOT NULL, trace_id TEXT NOT NULL, span_id TEXT NOT NULL, correlation_id TEXT NOT NULL, endpoint TEXT NOT NULL,
    message TEXT NOT NULL, has_error INTEGER NOT NULL, exception_type TEXT NOT NULL, exception_message TEXT NOT NULL, search_text TEXT NOT NULL DEFAULT '',
    payload_json BLOB NOT NULL);
CREATE TABLE metrics (
    id TEXT PRIMARY KEY, timestamp_utc TEXT NOT NULL, name TEXT NOT NULL, metric_type INTEGER NOT NULL, value REAL NOT NULL, unit TEXT NOT NULL,
    service_name TEXT NOT NULL, environment TEXT NOT NULL, instance_id TEXT NOT NULL, payload_json BLOB NOT NULL);
CREATE TABLE runtime_snapshots (
    id TEXT PRIMARY KEY, timestamp_utc TEXT NOT NULL, service_name TEXT NOT NULL, environment TEXT NOT NULL, instance_id TEXT NOT NULL,
    cpu_percent REAL NOT NULL, working_set_bytes INTEGER NOT NULL, managed_heap_bytes INTEGER NOT NULL, payload_json BLOB NOT NULL);
CREATE TABLE rollup_hourly (
    bucket_hour_utc TEXT NOT NULL, service_name TEXT NOT NULL, environment TEXT NOT NULL, instance_id TEXT NOT NULL, category TEXT NOT NULL, endpoint TEXT NOT NULL,
    request_count INTEGER NOT NULL, error_count INTEGER NOT NULL, slow_count INTEGER NOT NULL, sum_duration_ms REAL NOT NULL, max_duration_ms REAL NOT NULL,
    sum_memory_bytes INTEGER NOT NULL, s2xx INTEGER NOT NULL, s3xx INTEGER NOT NULL, s4xx INTEGER NOT NULL, s5xx INTEGER NOT NULL,
    PRIMARY KEY (bucket_hour_utc, service_name, environment, instance_id, category, endpoint));";

    private readonly string _directory = Directory.CreateTempSubdirectory("runtimelens-upgrade-").FullName;

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DatabaseOfVersion20_ShouldKeepItsTelemetry(bool partitioned)
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(_directory, "runtimelens.db");
        var now = DateTime.UtcNow;
        CreateVersion20Database(file, now);

        for (var start = 0; start < 2; start++)
        {
            using var store = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = file, EnableTimePartitioning = partitioned });

            var outbound = await store.QueryTracesAsync(new TraceQueryOptions { Category = "HttpClient" }, ct);
            outbound.Items.Should().ContainSingle("version 2.0 stored outbound calls with the category of inbound requests").Which.SpanId.Should().Be("client");

            var inbound = await store.QueryTracesAsync(new TraceQueryOptions { Category = "HTTP" }, ct);
            inbound.Items.Should().ContainSingle().Which.SpanId.Should().Be("server");

            (await store.GetTraceSpansAsync("trace-1", ct)).Should().HaveCount(3);

            var rollups = await store.QuerySpanRollupsAsync(new SpanRollupQuery { FromUtc = now.AddDays(-3), ToUtc = now, ResolutionSeconds = 3600 }, ct);
            rollups.Sum(r => r.Count).Should().Be(120, "hourly aggregates are converted exactly once");
            rollups.Sum(r => r.ErrorCount).Should().Be(4);
        }
    }

    internal static void CreateVersion20Schema(string file)
    {
        using var connection = new SqliteConnection($"Data Source={file};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Version20Schema;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task NewFiles_ShouldFindSpansTracesAndLogsOfAnyTimeSlot()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(_directory, "new.db");
        var midnight = DateTime.UtcNow.Date.AddDays(-1);
        TraceSnapshot Span(string id, string trace, DateTime start, string parent = "", string service = "Shop") => new()
        {
            SpanId = id, TraceId = trace, ParentSpanId = parent, IsEntry = service == "Stock", ServiceName = service, OperationName = id, Category = "HTTP", Kind = parent.Length == 0 ? TelemetrySpanKind.Client : TelemetrySpanKind.Server,
            StartTimestampUtc = start, DurationMs = 5
        };
        // The second trace starts right before midnight and is continued by another service on the next day.
        TraceSnapshot[] spans =
        [
            Span("noon", "trace-noon", midnight.AddHours(-12)),
            Span("late", "trace-night", midnight.AddMilliseconds(-20)), Span("early", "trace-night", midnight.AddMilliseconds(5), "late", "Shop"),
            Span("call", "trace-slot", midnight.AddMinutes(10).AddMilliseconds(-5)), Span("answer", "trace-slot", midnight.AddMinutes(10).AddMilliseconds(5), "call", "Stock")
        ];
        var logs = spans.Select(s => new LogRecord { TraceId = s.TraceId, Message = s.SpanId, TimestampUtc = s.StartTimestampUtc }).ToArray();

        using (var store = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = file }))
        {
            await store.StoreTracesBatchAsync(spans, ct);
            await store.StoreTracesBatchAsync(spans, ct);
            await store.StoreLogsBatchAsync(logs, ct);
            await store.StoreLogsBatchAsync(logs, ct);
        }

        // A new instance has not cached the days of the traces.
        using var reopened = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = file });
        (await reopened.QueryTracesAsync(new TraceQueryOptions { IncludeChildSpans = true }, ct)).TotalCount.Should().Be(5, "a repeated delivery replaces the rows");
        (await reopened.GetTraceByIdAsync("noon", ct))!.TraceId.Should().Be("trace-noon");
        (await reopened.GetTraceByIdAsync("trace-night", ct))!.SpanId.Should().Be("late");
        (await reopened.GetTraceSpansAsync("trace-night", ct)).Select(s => s.SpanId).Should().Equal("late", "early");

        var found = await reopened.QueryLogsAsync(new LogQueryOptions { TraceId = "trace-night" }, ct);
        found.Items.Select(l => l.Message).Should().Equal("early", "late");
        found = await reopened.QueryLogsAsync(new LogQueryOptions { TraceId = "trace-night", FromUtc = midnight, ToUtc = midnight.AddHours(1) }, ct);
        found.Items.Select(l => l.Message).Should().Equal("early");

        var links = await reopened.GetServiceLinksAsync(midnight, midnight.AddHours(1), ct);
        links.Should().ContainSingle("the call was sent in the time slot before it arrived").Which.CalleeService.Should().Be("Stock");

        var days = Directory.GetFiles(_directory, "new.*.db");
        days.Should().HaveCount(2);
        foreach (var day in days)
        {
            using var connection = new SqliteConnection($"Data Source={day};Mode=ReadOnly;Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('traces') WHERE name = 'slot' AND pk = 1;";
            command.ExecuteScalar().Should().Be(1L);
        }
    }

    private static void CreateVersion20Database(string file, DateTime now)
    {
        using var connection = new SqliteConnection($"Data Source={file};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        var time = now.AddMinutes(-5).ToString("O");
        var hour = now.AddDays(-2).ToString("yyyy-MM-ddTHH:00:00.0000000Z");

        string Span(string id, string parent, string name, string category, string details)
        {
            var payload = $$"""{"traceId":"trace-1","spanId":"{{id}}","parentSpanId":"{{parent}}","serviceName":"Shop","operationName":"{{name}}","category":"{{category}}","startTimestampUtc":"{{time}}","durationMs":12.5{{details}}}""";
            return $"INSERT INTO traces VALUES ('{id}','trace-1','{parent}','Shop','Production','shop-1','{name}','{category}','{name}',200,'{time}',12.5,0,0,0,0,0,'','',CAST('{payload}' AS BLOB));";
        }

        command.CommandText = Version20Schema
            + Span("server", "", "GET /orders", "HTTP", "")
            + Span("client", "server", "HTTP GET stock.example/items", "HTTP", ""","httpDetails":{"method":"GET","isOutgoing":true}""")
            + Span("query", "server", "SQL ShopDb", "SQL", "")
            + $"INSERT INTO rollup_hourly VALUES ('{hour}','Shop','Production','shop-1','HTTP','GET /orders',120,4,2,1500,90,0,116,0,0,4);";
        command.ExecuteNonQuery();
    }
}
