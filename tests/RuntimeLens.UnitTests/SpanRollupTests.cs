using AwesomeAssertions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using Xunit;

namespace RuntimeLens.UnitTests;

/// <summary>The numbers of all charts and alert rules come from rollups, so they must survive failed writes, high cardinality, and odd input.</summary>
public sealed class SpanRollupTests
{
    private static readonly DateTime Start = new(2026, 5, 4, 10, 0, 1, DateTimeKind.Utc);

    private static TraceSnapshot Request(string endpoint, DateTime start, double durationMs = 10) => new()
    {
        TraceId = "t", SpanId = Guid.NewGuid().ToString("N"), OperationName = endpoint, Endpoint = endpoint, Category = TelemetryCategories.Http, Kind = TelemetrySpanKind.Server, IsEntry = true,
        ServiceName = "orders", StartTimestampUtc = start, DurationMs = durationMs, HttpStatusCode = 200
    };

    [Fact]
    public void FailedWrite_ShouldBeRepeatedWithoutCountingTwice()
    {
        var buffer = new SpanRollupBuffer();
        var database = new Dictionary<string, SpanRollup>();
        void Save(IReadOnlyList<SpanRollup> rows)
        {
            foreach (var row in rows) database[row.Id] = row;
        }

        buffer.Add(Request("GET /", Start));
        buffer.TryTake(Start, force: true, out var lost).Should().BeTrue();
        buffer.Add(Request("GET /", Start));
        buffer.Restore(lost);
        buffer.TryTake(Start, force: true, out var second).Should().BeTrue();
        Save(second);

        // The database may have accepted a write whose acknowledgement got lost.
        buffer.Restore(second);
        buffer.Add(Request("GET /", Start));
        buffer.TryTake(Start, force: true, out var third).Should().BeTrue();
        Save(third);

        database.Values.Should().HaveCount(SpanRollupAggregator.DefaultResolutions.Length).And.OnlyContain(r => r.Count == 3 && r.Histogram.Count == 3);
        buffer.TryTake(Start, force: true, out _).Should().BeFalse("nothing changed");
    }

    [Fact]
    public void LongOutage_ShouldGiveUpTheFinestResolutionFirst()
    {
        const int minutes = 120;
        var buffer = new SpanRollupBuffer(maxPendingRows: 100);
        for (var i = 0; i < minutes; i++)
        {
            var time = Start.AddMinutes(i);
            buffer.Add(Request("GET /", time));
            if (buffer.TryTake(time, force: true, out var rows)) buffer.Restore(rows);
        }

        buffer.TryTake(Start.AddMinutes(minutes), force: true, out var kept).Should().BeTrue();
        kept.Count.Should().BeLessThanOrEqualTo(101);
        // Two hours are 60 buckets of 2 minutes, 2 of an hour, and one day. The remaining rows are the newest ones of 10 seconds.
        kept.Where(r => r.ResolutionSeconds == 120).Sum(r => r.Count).Should().Be(minutes);
        kept.Where(r => r.ResolutionSeconds == 3600).Sum(r => r.Count).Should().Be(minutes);
        kept.Where(r => r.ResolutionSeconds == 86_400).Sum(r => r.Count).Should().Be(minutes);
    }

    [Fact]
    public void HighCardinality_ShouldKeepTotalsInABoundedNumberOfRows()
    {
        var aggregator = new SpanRollupAggregator([60], maxOpenRows: 100);
        for (var i = 0; i < 5_000; i++) aggregator.Add(Request($"GET /generated/{i}", Start));

        var rows = aggregator.TakeDirty(Start);
        rows.Count.Should().BeLessThanOrEqualTo(110);
        rows.Sum(r => r.Count).Should().Be(5_000);
        rows.Select(r => r.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Buckets_ShouldNotDependOnTheKindOfTheTime()
    {
        var local = Start.ToLocalTime();
        SpanRollupAggregator.FloorToBucket(local, 86_400).Should().Be(new DateTime(2026, 5, 4, 0, 0, 0, DateTimeKind.Utc));
        SpanRollupAggregator.FloorToBucket(local, 3600).Should().Be(SpanRollupAggregator.FloorToBucket(Start, 3600));
    }

    [Fact]
    public void ImplausibleTimes_ShouldBecomeTheCurrentTime()
    {
        var now = new DateTime(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc);
        TelemetryNormalizer.NormalizeTimestamp(default, now).Should().Be(now);
        TelemetryNormalizer.NormalizeTimestamp(now.AddYears(5), now).Should().Be(now);
        TelemetryNormalizer.NormalizeTimestamp(now.AddDays(-400), now).Should().Be(now.AddDays(-400));
        TelemetryNormalizer.NormalizeTimestamp(now.AddMinutes(3), now).Should().Be(now.AddMinutes(3), "small clock differences are normal");
        TelemetryNormalizer.NormalizeTimestamp(now.ToLocalTime(), now).Should().Be(now);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-5)]
    public void InvalidDurations_ShouldNotSpoilTheStatistics(double duration)
    {
        var span = Request("GET /", DateTime.UtcNow, duration);
        TelemetryNormalizer.TryPrepareForStorage(span).Should().BeTrue();
        span.DurationMs.Should().Be(0);
        TelemetryNormalizer.TryPrepareForStorage(new TraceSnapshot { TraceId = null! }).Should().BeFalse();
    }

    [Fact]
    public void Retention_ShouldAcceptWindowsLongerThanTheCalendar()
    {
        var now = DateTime.UtcNow;
        RetentionWindow.GetCutoff(now, TimeSpan.MaxValue).Should().Be(DateTime.MinValue);
        RetentionWindow.GetCutoff(now, TimeSpan.FromDays(7)).Should().Be(now.AddDays(-7));
    }
}
