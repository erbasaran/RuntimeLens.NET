namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Supported visualization widget types for the RuntimeLens Dashboard Builder.
/// </summary>
public enum WidgetType
{
    KpiCard = 0,
    LineChart = 1,
    AreaChart = 2,
    BarChart = 3,
    StackedBar = 4,
    PieChart = 5,
    DonutChart = 6,
    DataTable = 7,
    Gauge = 8,
    Heatmap = 9,
    TopN = 10,
    LogStream = 11,
    TraceTimeline = 12,
    Histogram = 13,
    StatPanel = 14
}

/// <summary>
/// Strongly typed, whitelisted telemetry data sources for dashboard widgets.
/// </summary>
public enum WidgetDataSource
{
    OverviewKpis = 0,
    LatencySeries = 1,
    ThroughputSeries = 2,
    ErrorRateSeries = 3,
    StatusDistribution = 4,
    SlowestEndpoints = 5,
    BusiestEndpoints = 6,
    EndpointTable = 7,
    RuntimeCpuSeries = 8,
    RuntimeMemorySeries = 9,
    RuntimeGcSeries = 10,
    RuntimeThreadPoolSeries = 11,
    CustomMetricSeries = 12,
    RecentLogs = 13,
    RecentTraces = 14,
    LatencyHistogram = 15,
    LatencyHeatmap = 16,
    DependencyBreakdown = 17,
    ExceptionBreakdown = 18,
    ActiveAlerts = 19
}

/// <summary>
/// Individual widget layout and query configuration inside a custom dashboard.
/// </summary>
public sealed class DashboardWidgetDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public WidgetType Type { get; set; } = WidgetType.KpiCard;
    public WidgetDataSource DataSource { get; set; } = WidgetDataSource.OverviewKpis;
    public string MetricName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public int Limit { get; set; } = 10;
    public double? WarningThreshold { get; set; }
    public double? CriticalThreshold { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; } = 4;
    public int H { get; set; } = 2;
    public Dictionary<string, string> Options { get; set; } = new();
}

/// <summary>
/// Versioned JSON definition for a user-created or built-in dashboard.
/// </summary>
public sealed class DashboardDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public int SchemaVersion { get; set; } = 1;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public bool IsDefault { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public bool IsPublic { get; set; }
    public string? PublicToken { get; set; }
    public DateTime? PublicExpiresAtUtc { get; set; }
    public string PublicMaxTimeRange { get; set; } = "24h";
    public bool PublicAllowTimeRangeSelection { get; set; } = true;

    /// <summary>
    /// Services that the shared link shows, or <c>null</c> for all. Set to what the account that shared the dashboard may see.
    /// </summary>
    public List<string>? PublicServices { get; set; }

    public List<DashboardWidgetDefinition> Widgets { get; set; } = new();
}

/// <summary>
/// Validated query request issued by dashboard widgets against backend telemetry.
/// </summary>
public sealed class WidgetQueryRequest
{
    public WidgetDataSource DataSource { get; set; } = WidgetDataSource.OverviewKpis;
    public WidgetType WidgetType { get; set; } = WidgetType.KpiCard;
    public string MetricName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public int Limit { get; set; } = 20;
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
}

/// <summary>
/// Single normalized point or bucket returned by a widget query.
/// </summary>
public sealed class WidgetSeriesPoint
{
    public DateTime? TimestampUtc { get; set; }
    public string Label { get; set; } = string.Empty;
    public double Value { get; set; }
    public double? SecondaryValue { get; set; }
    public string Category { get; set; } = string.Empty;
    public Dictionary<string, string> Metadata { get; set; } = new();
}

/// <summary>
/// Normalized response envelope consumed by all 15 dashboard widget renderers.
/// </summary>
public sealed class WidgetQueryResult
{
    public WidgetDataSource DataSource { get; set; }
    public double PrimaryValue { get; set; }
    public double? SecondaryValue { get; set; }
    public string Unit { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<string> Columns { get; set; } = new();
    public List<WidgetSeriesPoint> Points { get; set; } = new();
    public List<Dictionary<string, string>> Rows { get; set; } = new();
}
