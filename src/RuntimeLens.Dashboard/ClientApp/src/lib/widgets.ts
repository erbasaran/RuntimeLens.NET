import type { DashboardWidget, WidgetDataSource, WidgetType } from '../types';
import type { Translate } from './i18n';
import { useRowHeight } from './viewport';

interface SourceInfo {
  /** Forms that suit the data, best one first. */
  types: WidgetType[];
  hasLimit?: boolean;
  /** Can be narrowed to one kind of span. */
  hasCategory?: boolean;
  /** Never part of a dashboard that is shared through a public link. */
  isSensitive?: boolean;
}

const SERIES: WidgetType[] = ['AreaChart', 'LineChart', 'BarChart', 'KpiCard', 'Gauge'];
const RANKING: WidgetType[] = ['TopN', 'BarChart', 'DonutChart', 'PieChart', 'KpiCard'];

export const WIDGET_SOURCES: Record<WidgetDataSource, SourceInfo> = {
  OverviewKpis: { types: ['StatPanel', 'KpiCard', 'Gauge'], hasCategory: true },
  ThroughputSeries: { types: ['StackedBar', 'BarChart', 'AreaChart', 'LineChart', 'KpiCard'], hasCategory: true },
  LatencySeries: { types: SERIES, hasCategory: true },
  ErrorRateSeries: { types: SERIES, hasCategory: true },
  LatencyHistogram: { types: ['Histogram', 'BarChart'], hasCategory: true },
  LatencyHeatmap: { types: ['Heatmap'], hasCategory: true },
  StatusDistribution: { types: ['DonutChart', 'PieChart', 'TopN', 'BarChart'] },
  SlowestEndpoints: { types: ['TopN', 'BarChart'], hasLimit: true, hasCategory: true },
  BusiestEndpoints: { types: ['TopN', 'BarChart'], hasLimit: true, hasCategory: true },
  EndpointTable: { types: ['DataTable'], hasLimit: true, hasCategory: true },
  RecentTraces: { types: ['TraceTimeline', 'DataTable'], hasLimit: true, hasCategory: true, isSensitive: true },
  RecentLogs: { types: ['LogStream', 'DataTable'], hasLimit: true, isSensitive: true },
  DependencyBreakdown: { types: RANKING, hasLimit: true, isSensitive: true },
  ExceptionBreakdown: { types: RANKING, hasLimit: true, isSensitive: true },
  ActiveAlerts: { types: ['DataTable', 'KpiCard'], hasLimit: true, isSensitive: true },
  RuntimeCpuSeries: { types: ['Gauge', 'AreaChart', 'LineChart', 'KpiCard'] },
  RuntimeMemorySeries: { types: ['LineChart', 'AreaChart', 'KpiCard'] },
  RuntimeGcSeries: { types: ['AreaChart', 'LineChart', 'BarChart', 'KpiCard', 'Gauge'] },
  RuntimeThreadPoolSeries: { types: ['LineChart', 'AreaChart', 'KpiCard'] },
  CustomMetricSeries: { types: SERIES },
};

export const WIDGET_WIDTHS = [3, 4, 6, 8, 12];
export const WIDGET_CATEGORIES = ['HTTP', 'HttpClient', 'SQL', 'NoSQL', 'REDIS', 'Messaging', 'Search', 'RPC', 'Method'];

export const getSourceLabel = (source: WidgetDataSource, t: Translate): string => t(`Source_${source}`, source);
export const getWidgetTypeLabel = (type: WidgetType, t: Translate): string => t(`WidgetType_${type}`, type);

/** Titles the built-in dashboards were created with. As long as nobody changed them, they follow the language. */
const BUILT_IN_TITLES: Record<string, string> = {
  'Application Performance Overview': 'DashboardPerformance',
  '.NET Runtime & Diagnostics': 'DashboardRuntime',
  'Throughput & Latency': 'KeyFigures',
  'Request Latency Trend': 'Source_LatencySeries',
  'Requests over Time': 'Source_ThroughputSeries',
  'HTTP Status Distribution': 'Source_StatusDistribution',
  'Slowest Endpoints': 'Source_SlowestEndpoints',
  'Latency Distribution Histogram': 'Source_LatencyHistogram',
  'Recent Root Traces': 'Source_RecentTraces',
  'CPU Usage (%)': 'Source_RuntimeCpuSeries',
  'Memory Usage (MB)': 'Source_RuntimeMemorySeries',
  'GC Pause Time': 'Source_RuntimeGcSeries',
  'Dependencies Breakdown': 'Source_DependencyBreakdown',
  'Live Application Logs': 'Source_RecentLogs',
};

export const getTitle = (title: string, t: Translate): string => (title in BUILT_IN_TITLES ? t(BUILT_IN_TITLES[title], title) : title);

const SPANS: Record<number, string> = {
  2: 'md:col-span-4 xl:col-span-2',
  3: 'md:col-span-6 xl:col-span-3',
  4: 'md:col-span-6 xl:col-span-4',
  5: 'md:col-span-6 xl:col-span-5',
  6: 'md:col-span-6 xl:col-span-6',
  7: 'md:col-span-12 xl:col-span-7',
  8: 'md:col-span-12 xl:col-span-8',
  9: 'md:col-span-12 xl:col-span-9',
  10: 'md:col-span-12 xl:col-span-10',
  11: 'md:col-span-12 xl:col-span-11',
  12: 'md:col-span-12 xl:col-span-12',
};

export const getSpanClass = (widget: Pick<DashboardWidget, 'w'>): string => SPANS[widget.w] ?? SPANS[6];
export const useBodyHeight = ({ h }: Pick<DashboardWidget, 'h'>): number => useRowHeight(h <= 1 ? 104 : h * 128 - 16);

let lastId = 0;
export const createId = (prefix: string): string => `${prefix}-${Date.now().toString(36)}-${(lastId += 1)}`;
