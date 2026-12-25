import React, { useMemo } from 'react';
import type { DashboardWidget, WidgetDataSource, WidgetQueryResult, WidgetSeriesPoint } from '../types';
import { formatDuration, formatNumber, formatPercent, formatRate, formatTimestamp, formatValue, text } from '../lib/format';
import { type Translate, usePrefs } from '../lib/i18n';
import { getAlertStateLabel, getRuleName, getSystemName } from '../lib/telemetry';
import { getTitle, useBodyHeight } from '../lib/widgets';
import { type ChartPalette, EChart, getAxisStyle, getTooltipStyle, tooltipHtml, useChartPalette } from './EChart';
import { type ChartSeries, TimeSeriesChart } from './TimeSeriesChart';
import { Badge, MeterBar, SeverityBadge, Sparkline } from './UiPrimitives';

export interface WidgetViewProps {
  widget: Pick<DashboardWidget, 'title' | 'type' | 'h' | 'warningThreshold' | 'criticalThreshold'>;
  result: WidgetQueryResult;
  onInspect?: (spanId: string) => void;
  onSelectRange?: (from: number, to: number) => void;
}

const MAX_SLICES = 7;

const CAPTIONS: Record<string, string> = {
  requests: 'Requests',
  rps: 'Throughput',
  avgLatency: 'AvgLatency',
  p95Latency: 'P95Latency',
  errorRate: 'ErrorRate',
  activeAlerts: 'ActiveAlerts',
};

/** Points carry a key when their caption is fixed; other captions are names from telemetry. */
function getCaption(point: WidgetSeriesPoint, t: Translate): string {
  const key = point.metadata?.key ?? '';
  if (key.startsWith('system:')) return getSystemName(key.slice(7));
  if (key.startsWith('status')) return `${key.slice(6)} · ${t(`Status${key.slice(6)}`, point.label)}`;
  return CAPTIONS[key] ? t(CAPTIONS[key]) : point.label;
}

const STATUS_COLORS: Record<string, keyof Pick<ChartPalette, 'ok' | 'warn' | 'crit'>> = { green: 'ok', amber: 'warn', red: 'crit' };
const isStatusPoint = (point: WidgetSeriesPoint): boolean => (point.metadata?.key ?? '').startsWith('status');

const getColor = (point: WidgetSeriesPoint, index: number, palette: ChartPalette): string => {
  if (!isStatusPoint(point)) return palette.series[index % palette.series.length];
  const status = STATUS_COLORS[point.category ?? ''];
  return status ? palette[status] : palette.series[0];
};

type ViewKind = 'kpi' | 'stats' | 'gauge' | 'series' | 'traces' | 'heatmap' | 'histogram' | 'pie' | 'ranked' | 'table' | 'points' | 'empty';

/** The form follows the widget type as long as the data has the shape for it. */
function selectView(type: string, source: WidgetDataSource | undefined, result: WidgetQueryResult): ViewKind {
  const points = result.points ?? [];
  const rows = result.rows ?? [];
  if (type === 'KpiCard') return 'kpi';
  if (type === 'Gauge') return 'gauge';
  if (rows.length > 0) return 'table';
  if (points.length === 0) return 'empty';
  if (type === 'DataTable' || type === 'LogStream') return 'points';
  if (source === 'RecentTraces') return 'traces';
  if (source === 'LatencyHeatmap') return 'heatmap';
  if (source === 'LatencyHistogram') return 'histogram';
  if (source === 'OverviewKpis') return 'stats';
  if (points[0].timestampUtc) return 'series';
  return type === 'PieChart' || type === 'DonutChart' ? 'pie' : 'ranked';
}

export const WidgetView: React.FC<WidgetViewProps> = (props) => {
  const { t } = usePrefs();
  const { widget, result } = props;
  const height = useBodyHeight(widget);
  switch (selectView(widget.type, result.dataSource, result)) {
    case 'kpi':
      return <KpiView {...props} />;
    case 'gauge':
      return <GaugeView {...props} />;
    case 'stats':
      return <StatsView {...props} />;
    case 'series':
      return <SeriesView {...props} />;
    case 'traces':
      return <TracesChart {...props} />;
    case 'heatmap':
      return <HeatmapView {...props} />;
    case 'histogram':
      return <HistogramView {...props} />;
    case 'pie':
      return <PieView {...props} />;
    case 'ranked':
      return <RankedView {...props} />;
    case 'table':
      return <RowsTable {...props} />;
    case 'points':
      return <PointsTable {...props} />;
    default:
      return (
        <div className="flex items-center justify-center p-4 text-center text-xs text-ink-muted" style={{ minHeight: height }}>
          {t('NoData')}
        </div>
      );
  }
};

function getLevel({ warningThreshold, criticalThreshold }: WidgetViewProps['widget'], value: number): 'Critical' | 'Warning' | null {
  if (criticalThreshold != null && value >= criticalThreshold) return 'Critical';
  return warningThreshold != null && value >= warningThreshold ? 'Warning' : null;
}

function describeKpi(result: WidgetQueryResult, t: Translate): string {
  const points = result.points ?? [];
  switch (result.dataSource) {
    case 'OverviewKpis': {
      const get = (key: string) => points.find((p) => p.metadata?.key === key)?.value ?? 0;
      return `${t('AvgLatency')} · ${formatNumber(get('requests'))} ${t('Requests')} · ${formatRate(get('rps'))} · ${t('ErrorRate')} ${formatPercent(get('errorRate'))}`;
    }
    case 'LatencySeries':
      return `${t('AvgLatency')} · P95 ${formatDuration(result.secondaryValue)}`;
    case 'ThroughputSeries':
      return `${t('Requests')} · ${t('ErrorCount', { count: formatNumber(result.secondaryValue) })}`;
    case 'ErrorRateSeries':
      return t('ErrorRate');
    case 'RuntimeMemorySeries':
      return `${t('WorkingSet')} · ${t('GcHeap')} ${formatValue(result.secondaryValue ?? 0, 'MB')}`;
    case 'RuntimeThreadPoolSeries':
      return `${t('Threads')} · ${t('ThreadQueue')} ${formatNumber(result.secondaryValue)}`;
    case 'CustomMetricSeries':
      return text(result.summary);
    default:
      return '';
  }
}

const KpiView: React.FC<WidgetViewProps> = ({ widget, result }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const value = result.primaryValue ?? 0;
  const level = getLevel(widget, value);
  const trend = (result.points ?? []).filter((p) => p.timestampUtc).map((p) => p.value);
  return (
    <div className="flex flex-col justify-center px-4 py-3" style={{ minHeight: useBodyHeight(widget) }}>
      <div className="flex items-end justify-between gap-3">
        <div className="min-w-0">
          <div className="flex flex-wrap items-center gap-2">
            <span className="text-3xl leading-tight font-semibold tracking-tight tabular-nums">{formatValue(value, result.unit)}</span>
            {level && <SeverityBadge severity={level} />}
          </div>
          <div className="mt-1 text-2xs text-ink-muted">{describeKpi(result, t)}</div>
        </div>
        {trend.length > 1 && (
          <div className="w-24 shrink-0">
            <Sparkline values={trend} color={palette.series[0]} height={36} />
          </div>
        )}
      </div>
    </div>
  );
};

const StatsView: React.FC<WidgetViewProps> = ({ result }) => {
  const { t } = usePrefs();
  return (
    <dl className="grid grid-cols-[repeat(auto-fit,minmax(8.5rem,1fr))] gap-px overflow-hidden bg-borderc-subtle">
      {(result.points ?? []).map((point) => (
        <div key={point.label} className="bg-surface-1 px-4 py-3.5">
          <dt className="truncate text-2xs text-ink-muted">{getCaption(point, t)}</dt>
          <dd className="mt-1 text-xl leading-tight font-semibold tracking-tight tabular-nums">{formatValue(point.value, point.category)}</dd>
        </div>
      ))}
    </dl>
  );
};

const GaugeView: React.FC<WidgetViewProps> = ({ widget, result }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const value = result.primaryValue ?? 0;
  const level = getLevel(widget, value);
  const height = useBodyHeight(widget);
  const option = useMemo(() => {
    const max = result.unit === '%' ? 100 : Math.max((widget.criticalThreshold ?? 0) * 1.25, value * 1.4, 1);
    return {
      series: [
        {
          type: 'gauge',
          startAngle: 205,
          endAngle: -25,
          min: 0,
          max,
          center: ['50%', '62%'],
          radius: '105%',
          progress: { show: true, width: 12 * palette.scale, roundCap: true, itemStyle: { color: level === 'Critical' ? palette.crit : level === 'Warning' ? palette.warn : palette.series[0] } },
          pointer: { show: false },
          anchor: { show: false },
          axisLine: { roundCap: true, lineStyle: { width: 12 * palette.scale, color: [[1, palette.gridLine]] } },
          axisTick: { show: false },
          splitLine: { show: false },
          axisLabel: { show: false },
          title: { show: false },
          detail: { fontSize: 28 * palette.scale, fontWeight: 600, fontFamily: palette.fontFamily, color: palette.text, offsetCenter: [0, '-4%'], formatter: () => formatValue(value, result.unit) },
          data: [{ value }],
        },
      ],
    };
  }, [result, widget.criticalThreshold, value, level, palette]);
  return (
    <div className="relative">
      <EChart option={option} height={height} label={`${getTitle(widget.title, t)}: ${formatValue(value, result.unit)}`} />
      <div className="absolute inset-x-0 bottom-3 flex justify-center text-2xs text-ink-muted">{level ? <SeverityBadge severity={level} /> : <Badge tone="ok">{t('Health_healthy')}</Badge>}</div>
    </div>
  );
};

/** Names of the lines. A second value in another unit has no place on the same axis and stays out. */
function getSeriesNames(result: WidgetQueryResult, title: string, t: Translate): [string, string?] {
  switch (result.dataSource) {
    case 'LatencySeries':
      return [t('AvgShort'), 'P95'];
    case 'ThroughputSeries':
      return [t('Requests'), t('Failed')];
    case 'ErrorRateSeries':
      return [t('ErrorRate')];
    case 'RuntimeCpuSeries':
      return [t('CpuUsage')];
    case 'RuntimeMemorySeries':
      return [t('WorkingSet'), t('GcHeap')];
    case 'RuntimeGcSeries':
      return [t('GcPause')];
    case 'RuntimeThreadPoolSeries':
      return [t('Threads'), t('ThreadQueue')];
    default:
      return [text(result.summary) || title];
  }
}

/** Sources with one value per interval; the others are measurements at a moment. */
const BUCKETED_SOURCES: Array<WidgetDataSource | undefined> = ['ThroughputSeries', 'LatencySeries', 'ErrorRateSeries'];

const SeriesView: React.FC<WidgetViewProps> = ({ widget, result, onSelectRange }) => {
  const { t, lang } = usePrefs();
  const height = useBodyHeight(widget);
  const palette = useChartPalette();
  const title = getTitle(widget.title, t);
  const { series, stepSeconds } = useMemo(() => {
    const points = result.points ?? [];
    const times = points.map((p) => new Date(p.timestampUtc ?? 0).getTime());
    const isBar = widget.type === 'BarChart' || widget.type === 'StackedBar';
    const [first, second] = getSeriesNames(result, title, t);
    // Bars stand on top of each other, so the failed calls are taken out of the total.
    const isThroughput = result.dataSource === 'ThroughputSeries';
    const isSplit = isThroughput && isBar;
    const hasGaps = result.dataSource === 'LatencySeries';
    const pick = (select: (p: WidgetSeriesPoint) => number): Array<[number, number | null]> => points.map((p, i) => [times[i], hasGaps && p.value === 0 ? null : select(p)]);
    const style = { type: isBar ? ('bar' as const) : ('line' as const), stack: isSplit ? 'total' : undefined };
    const { primaryValue = 0, secondaryValue } = result;
    const describe = (value: number | null | undefined) => (value == null ? undefined : formatValue(value, result.unit));
    const list: ChartSeries[] = [
      { name: isSplit ? t('Successful') : first, color: palette.series[0], area: widget.type === 'AreaChart', summary: describe(isSplit ? (primaryValue ?? 0) - (secondaryValue ?? 0) : primaryValue), data: pick((p) => (isSplit ? p.value - (p.secondaryValue ?? 0) : p.value)), ...style },
    ];
    if (second) list.push({ name: second, color: isThroughput ? palette.crit : palette.series[1], summary: describe(secondaryValue), data: pick((p) => p.secondaryValue ?? 0), ...style });
    return { series: list, stepSeconds: times.length > 1 ? (times[1] - times[0]) / 1000 : 10 };
  }, [result, widget.type, title, palette, t, lang]);
  return (
    <div className="px-4 py-2">
      <TimeSeriesChart isBucketed={BUCKETED_SOURCES.includes(result.dataSource)} height={height - 16} series={series} stepSeconds={stepSeconds} label={title} format={(value) => formatValue(value, result.unit)} onSelectRange={onSelectRange} />
    </div>
  );
};

const TracesChart: React.FC<WidgetViewProps> = ({ widget, result, onInspect }) => {
  const { t } = usePrefs();
  const height = useBodyHeight(widget);
  const palette = useChartPalette();
  const states = [
    { id: 'OK', label: t('Successful'), color: palette.series[0] },
    { id: 'Slow', label: t('Slow'), color: palette.warn },
    { id: 'Error', label: t('Failed'), color: palette.crit },
  ];
  const option = useMemo(() => {
    const points = result.points ?? [];
    const axis = getAxisStyle(palette);
    return {
      grid: { top: 8, right: 8, bottom: 4, left: 4, outerBoundsMode: 'same', outerBoundsContain: 'axisLabel' },
      tooltip: {
        ...getTooltipStyle(palette),
        trigger: 'item',
        formatter: ({ dataIndex }: { dataIndex: number }) => tooltipHtml(points[dataIndex].label, [{ label: formatTimestamp(points[dataIndex].timestampUtc), value: formatDuration(points[dataIndex].value) }]),
      },
      xAxis: { ...axis, type: 'category', data: points.map((p) => formatTimestamp(p.timestampUtc, false).slice(11)), splitLine: { show: false } },
      yAxis: { ...axis, type: 'value', splitNumber: 3, axisLine: { show: false }, axisLabel: { ...axis.axisLabel, formatter: (value: number) => formatDuration(value) } },
      series: [
        {
          type: 'bar',
          barMaxWidth: 26 * palette.scale,
          barMinHeight: 3,
          cursor: onInspect ? 'pointer' : 'default',
          data: points.map((p) => ({ value: p.value, itemStyle: { color: states.find((s) => s.id === p.category)?.color ?? palette.series[0], borderRadius: [3, 3, 0, 0] } })),
        },
      ],
    };
  }, [result, palette, t, Boolean(onInspect)]);
  return (
    <div className="px-4 py-2">
      <Legend items={states} />
      <EChart
        option={option}
        height={height - 16 - LEGEND_HEIGHT * palette.scale}
        label={getTitle(widget.title, t)}
        onClick={({ dataIndex }) => {
          const spanId = result.points?.[dataIndex ?? -1]?.metadata?.spanId;
          if (spanId) onInspect?.(spanId);
        }}
      />
    </div>
  );
};

const LEGEND_HEIGHT = 24;

const Legend: React.FC<{ items: Array<{ id: string; label: string; color: string }> }> = ({ items }) => (
  <ul className="flex h-6 flex-wrap items-center gap-x-4 gap-y-1 px-1 text-2xs text-ink-muted">
    {items.map((item) => (
      <li key={item.id} className="flex items-center gap-1.5">
        <span className="h-2 w-2 rounded-[2px]" style={{ backgroundColor: item.color }} aria-hidden />
        {item.label}
      </li>
    ))}
  </ul>
);

const HistogramView: React.FC<WidgetViewProps> = ({ widget, result }) => {
  const { t, lang } = usePrefs();
  const height = useBodyHeight(widget);
  const palette = useChartPalette();
  const option = useMemo(() => {
    const points = result.points ?? [];
    const axis = getAxisStyle(palette);
    const total = points.reduce((sum, p) => sum + p.value, 0);
    return {
      grid: { top: 10, right: 8, bottom: 4, left: 4, outerBoundsMode: 'same', outerBoundsContain: 'axisLabel' },
      tooltip: {
        ...getTooltipStyle(palette),
        trigger: 'axis',
        axisPointer: { type: 'shadow', shadowStyle: { color: palette.gridLine } },
        formatter: (items: Array<{ dataIndex: number }>) => {
          const point = points[items[0].dataIndex];
          return tooltipHtml(point.label, [{ label: t('Calls'), value: `${formatNumber(point.value)} (${formatPercent(total > 0 ? (point.value / total) * 100 : 0)})` }]);
        },
      },
      xAxis: { ...axis, type: 'category', data: points.map((p) => p.label), splitLine: { show: false } },
      yAxis: { ...axis, type: 'value', splitNumber: 3, minInterval: 1, axisLine: { show: false }, axisLabel: { ...axis.axisLabel, formatter: (value: number) => formatNumber(value) } },
      series: [{ type: 'bar', barCategoryGap: '8%', itemStyle: { color: palette.series[0], borderRadius: [4, 4, 0, 0] }, data: points.map((p) => p.value) }],
    };
  }, [result, palette, t, lang]);
  return (
    <div className="px-4 py-2">
      <EChart option={option} height={height - 16} label={getTitle(widget.title, t)} />
    </div>
  );
};

const HeatmapView: React.FC<WidgetViewProps> = ({ widget, result }) => {
  const { t, lang, dir } = usePrefs();
  const palette = useChartPalette();
  const height = useBodyHeight(widget);
  const { option, peak } = useMemo(() => {
    const points = result.points ?? [];
    const axis = getAxisStyle(palette);
    const levels = [t('Fast'), t('Medium'), t('Slow')];
    const cells = points.flatMap((p, x) => [p.value, p.secondaryValue ?? 0, Number(p.metadata?.slow ?? 0)].map((value, y): [number, number, number] => [x, y, value]));
    const peak = Math.max(1, ...cells.map(([, , value]) => value));
    const option = {
      grid: { top: 8, right: 8, bottom: 4, left: 4, outerBoundsMode: 'same', outerBoundsContain: 'axisLabel' },
      tooltip: {
        ...getTooltipStyle(palette),
        formatter: ({ value: [x, y, count] }: { value: [number, number, number] }) => tooltipHtml(formatTimestamp(points[x].timestampUtc, false), [{ label: levels[y], value: formatNumber(count) }]),
      },
      xAxis: { ...axis, type: 'category', data: points.map((p) => formatTimestamp(p.timestampUtc, false).slice(p.label.length > 8 ? 5 : 11, 16)), splitLine: { show: false }, axisLine: { show: false } },
      yAxis: { ...axis, type: 'category', data: levels, splitLine: { show: false }, axisLine: { show: false } },
      visualMap: { show: false, min: 0, max: peak, inRange: { color: palette.sequential } },
      series: [{ type: 'heatmap', data: cells, itemStyle: { borderColor: palette.surface, borderWidth: 2, borderRadius: 3 }, emphasis: { itemStyle: { borderColor: palette.text } } }],
    };
    return { option, peak };
  }, [result, palette, t, lang]);
  return (
    <div className="px-4 py-2">
      <div className="flex h-6 items-center justify-end gap-2 px-1 text-2xs text-ink-muted tabular-nums">
        <span>{t('Calls')}</span>
        <span className="text-ink-secondary">0</span>
        <span className="h-2 w-24 rounded-full" style={{ backgroundImage: `linear-gradient(to ${dir === 'rtl' ? 'left' : 'right'}, ${palette.sequential.join(', ')})` }} aria-hidden />
        <span className="text-ink-secondary">{formatNumber(peak)}</span>
      </div>
      <EChart option={option} height={height - 16 - LEGEND_HEIGHT * palette.scale} label={getTitle(widget.title, t)} />
    </div>
  );
};

const PieView: React.FC<WidgetViewProps> = ({ widget, result }) => {
  const { t, lang } = usePrefs();
  const palette = useChartPalette();
  const { slices, total } = useMemo(() => {
    const points = result.points ?? [];
    const list = points.slice(0, MAX_SLICES).map((p, index) => ({ name: getCaption(p, t), value: p.value, color: getColor(p, index, palette) }));
    const rest = points.slice(MAX_SLICES).reduce((sum, p) => sum + p.value, 0);
    if (rest > 0) list.push({ name: t('Other'), value: rest, color: palette.muted });
    return { slices: list, total: points.reduce((sum, p) => sum + p.value, 0) };
  }, [result, palette, t]);
  const option = useMemo(
    () => ({
      tooltip: {
        ...getTooltipStyle(palette),
        trigger: 'item',
        formatter: ({ dataIndex }: { dataIndex: number }) => tooltipHtml(slices[dataIndex].name, [{ label: formatPercent((slices[dataIndex].value / total) * 100), value: formatNumber(slices[dataIndex].value), color: slices[dataIndex].color }]),
      },
      title:
        widget.type === 'DonutChart'
          ? { text: formatValue(total, 'count'), left: 'center', top: 'center', textStyle: { color: palette.text, fontSize: 20 * palette.scale, fontWeight: 600, fontFamily: palette.fontFamily } }
          : undefined,
      series: [
        {
          type: 'pie',
          radius: widget.type === 'DonutChart' ? ['66%', '92%'] : ['0%', '92%'],
          itemStyle: { borderColor: palette.surface, borderWidth: 2, borderRadius: widget.type === 'DonutChart' ? 4 : 0 },
          label: { show: false },
          emphasis: { scaleSize: 3 },
          data: slices.map((s) => ({ name: s.name, value: s.value, itemStyle: { color: s.color } })),
        },
      ],
    }),
    [slices, total, palette, widget.type, lang]
  );
  const height = useBodyHeight(widget);
  return (
    <div className="flex flex-wrap items-center gap-x-4 gap-y-2 px-4 py-3" style={{ minHeight: height }}>
      <div className="mx-auto min-w-36 flex-1 basis-36">
        <EChart option={option} height={Math.min(height - 24, 260 * palette.scale)} label={getTitle(widget.title, t)} />
      </div>
      <ul className="min-w-44 flex-[1.4] basis-44 space-y-1.5 overflow-y-auto text-xs" style={{ maxHeight: height - 24 }}>
        {slices.map((slice) => (
          <li key={slice.name} className="flex items-center gap-2">
            <span className="h-2 w-2 shrink-0 rounded-[2px]" style={{ backgroundColor: slice.color }} aria-hidden />
            <span className="line-clamp-2 min-w-0 flex-1 leading-tight break-words text-ink-secondary" title={slice.name}>
              {slice.name}
            </span>
            <span className="font-medium tabular-nums">{formatNumber(slice.value)}</span>
            <span className="w-12 text-end text-2xs text-ink-muted tabular-nums">{formatPercent(total > 0 ? (slice.value / total) * 100 : 0)}</span>
          </li>
        ))}
      </ul>
    </div>
  );
};

/** Long names stay readable next to horizontal bars. */
const RankedView: React.FC<WidgetViewProps> = ({ widget, result }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const points = result.points ?? [];
  const max = Math.max(...points.map((p) => p.value), 0);
  return (
    <ol className="flex flex-col gap-1 overflow-y-auto px-4 py-2" style={{ height: useBodyHeight(widget) }}>
      {points.map((point) => {
        const caption = getCaption(point, t);
        return (
          <li key={point.label} className="flex max-h-16 min-h-8.5 flex-1 flex-col justify-center">
            <div className="mb-1 flex items-baseline justify-between gap-3 text-xs">
              <span className={`min-w-0 truncate text-ink-secondary ${point.metadata?.key ? '' : 'font-mono text-2xs'}`} title={caption}>
                {caption}
              </span>
              <span className="shrink-0 font-semibold tabular-nums">{formatValue(point.value, result.unit)}</span>
            </div>
            <MeterBar percent={max > 0 ? (point.value / max) * 100 : 0} color={isStatusPoint(point) ? getColor(point, 0, palette) : palette.series[0]} />
          </li>
        );
      })}
    </ol>
  );
};

interface Column {
  label: string;
  isNumeric?: boolean;
  isWide?: boolean;
  render?: (value: string, row: Record<string, string>, t: Translate) => React.ReactNode;
}

const COLUMNS: Record<string, Column> = {
  Endpoint: { label: 'ColEndpoint', isWide: true, render: (value) => <span className="font-mono text-2xs">{value}</span> },
  Calls: { label: 'Calls', isNumeric: true, render: (value) => formatNumber(value) },
  'Avg (ms)': { label: 'AvgShort', isNumeric: true, render: (value) => formatDuration(value) },
  'P95 (ms)': { label: 'P95Latency', isNumeric: true, render: (value) => formatDuration(value) },
  'Error %': { label: 'ErrorRate', isNumeric: true, render: (value) => formatPercent(value) },
  Timestamp: { label: 'ColDate', render: (value) => <span className="text-ink-muted tabular-nums">{formatTimestamp(value)}</span> },
  Severity: { label: 'ColSeverity', render: (value) => <SeverityBadge severity={value} /> },
  Category: { label: 'ColCategory', render: (value) => <span className="font-mono text-2xs text-ink-secondary">{value}</span> },
  Message: { label: 'ColMessage', isWide: true },
  Rule: { label: 'Rule', render: (value, row, t) => getRuleName({ ruleId: row.RuleId, ruleName: value }, t) },
  State: { label: 'ColStatus', render: (value, _, t) => getAlertStateLabel(value, t) },
};

const RowsTable: React.FC<WidgetViewProps> = ({ widget, result, onInspect }) => {
  const { t } = usePrefs();
  const columns = (result.columns ?? []).filter((name) => name !== 'TraceId');
  return (
    <div className="overflow-auto" style={{ height: useBodyHeight(widget) }}>
      <table className="rl-table">
        <thead className="sticky top-0 z-10 bg-surface-1">
          <tr>
            {columns.map((name) => (
              <th key={name} className={COLUMNS[name]?.isNumeric ? 'text-end' : ''}>
                {COLUMNS[name] ? t(COLUMNS[name].label) : name}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {(result.rows ?? []).map((row, index) => {
            const inspect = row.TraceId && onInspect ? () => onInspect(row.TraceId) : undefined;
            return (
              <tr key={index} onClick={inspect} className={inspect ? 'cursor-pointer' : ''}>
                {columns.map((name) => {
                  const column = COLUMNS[name];
                  const value = text(row[name]);
                  return (
                    <td key={name} className={`truncate ${column?.isNumeric ? 'text-end tabular-nums' : column?.isWide ? 'w-full max-w-0 min-w-52' : 'max-w-56 whitespace-nowrap'}`} title={column?.isNumeric ? undefined : value}>
                      {column?.render?.(value, row, t) ?? value}
                    </td>
                  );
                })}
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
};

const PointsTable: React.FC<WidgetViewProps> = ({ widget, result, onInspect }) => {
  const { t } = usePrefs();
  const points = [...(result.points ?? [])].reverse();
  return (
    <div className="overflow-auto" style={{ height: useBodyHeight(widget) }}>
      <table className="rl-table">
        <thead className="sticky top-0 z-10 bg-surface-1">
          <tr>
            <th>{t('ColDate')}</th>
            <th>{t('ColName')}</th>
            <th className="text-end">{t('Value')}</th>
          </tr>
        </thead>
        <tbody>
          {points.map((point, index) => {
            const spanId = point.metadata?.spanId;
            const inspect = spanId && onInspect ? () => onInspect(spanId) : undefined;
            return (
              <tr key={index} onClick={inspect} className={inspect ? 'cursor-pointer' : ''}>
                <td className="whitespace-nowrap text-ink-muted tabular-nums">{point.timestampUtc ? formatTimestamp(point.timestampUtc) : '—'}</td>
                <td className="w-full max-w-0 min-w-52 truncate font-mono text-2xs">{getCaption(point, t)}</td>
                <td className={`text-end whitespace-nowrap tabular-nums ${point.category === 'Error' ? 'text-crit-ink' : point.category === 'Slow' ? 'text-warn-ink' : ''}`}>{formatValue(point.value, result.unit)}</td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
};
