import React, { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import {
  AlertTriangle,
  Copy,
  Download,
  Edit3,
  ExternalLink,
  Globe,
  GripVertical,
  LayoutGrid,
  Link2,
  Plus,
  RefreshCw,
  Save,
  ShieldCheck,
  Trash2,
  Upload,
  X,
} from 'lucide-react';
import type {
  DashboardDefinition,
  DashboardShareResponse,
  DashboardWidget,
  GlobalFilterState,
  WidgetDataSource,
  WidgetQueryResult,
  WidgetType,
} from '../types';
import {
  apiGet,
  apiMutate,
  copyToClipboard,
  formatApiError,
  formatCompact,
  formatDuration,
  getBootConfig,
  hasRolePermission,
  globalFilterParams,
  isAbortError,
  resolveFilterBounds,
} from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { EChart, useChartPalette } from '../components/EChart';
import { Badge, Checkbox, EmptyState, ErrorState, LoadingState, SlideOverDrawer, severityTone } from '../components/UiPrimitives';
import { SelectDropdown, type SelectOption } from '../components/SelectDropdown';

interface DashboardsViewProps {
  filters: GlobalFilterState;
  refreshTick: number;
  onInspectTrace: (traceId: string) => void;
  onNotify: (msg: string, tone?: 'ok' | 'error' | 'info') => void;
}

const WIDGET_TYPE_OPTIONS: SelectOption[] = [
  { value: 'KpiCard', label: 'KpiCard', description: 'Single headline metric & summary' },
  { value: 'StatPanel', label: 'StatPanel', description: 'Multi-metric KPI strip' },
  { value: 'AreaChart', label: 'AreaChart', description: 'Gradient filled time-series trend' },
  { value: 'LineChart', label: 'LineChart', description: 'Multi-series smooth line chart' },
  { value: 'BarChart', label: 'BarChart', description: 'Vertical bar comparison' },
  { value: 'StackedBar', label: 'StackedBar', description: 'Stacked primary & secondary bars' },
  { value: 'PieChart', label: 'PieChart', description: 'Proportional slice breakdown' },
  { value: 'DonutChart', label: 'DonutChart', description: 'Ring chart with center total' },
  { value: 'Gauge', label: 'Gauge', description: 'Radial threshold progress dial' },
  { value: 'Histogram', label: 'Histogram', description: 'Latency bucket distribution' },
  { value: 'Heatmap', label: 'Heatmap', description: 'Fast / Med / Slow intensity matrix' },
  { value: 'TopN', label: 'TopN', description: 'Horizontal ranked bar list' },
  { value: 'TraceTimeline', label: 'TraceTimeline', description: 'Clickable root trace latency bars' },
  { value: 'DataTable', label: 'DataTable', description: 'Structured multi-column table' },
  { value: 'LogStream', label: 'LogStream', description: 'Compact recent logs table' },
];

const DATA_SOURCE_OPTIONS: SelectOption[] = [
  { value: 'OverviewKpis', label: 'OverviewKpis', badge: 'KPI' },
  { value: 'LatencySeries', label: 'LatencySeries', badge: 'APM' },
  { value: 'ThroughputSeries', label: 'ThroughputSeries', badge: 'APM' },
  { value: 'ErrorRateSeries', label: 'ErrorRateSeries', badge: 'APM' },
  { value: 'StatusDistribution', label: 'StatusDistribution', badge: 'HTTP' },
  { value: 'SlowestEndpoints', label: 'SlowestEndpoints', badge: 'APM' },
  { value: 'BusiestEndpoints', label: 'BusiestEndpoints', badge: 'APM' },
  { value: 'EndpointTable', label: 'EndpointTable', badge: 'TABLE' },
  { value: 'RuntimeCpuSeries', label: 'RuntimeCpuSeries', badge: 'CLR' },
  { value: 'RuntimeMemorySeries', label: 'RuntimeMemorySeries', badge: 'CLR' },
  { value: 'RuntimeGcSeries', label: 'RuntimeGcSeries', badge: 'CLR' },
  { value: 'RuntimeThreadPoolSeries', label: 'RuntimeThreadPoolSeries', badge: 'CLR' },
  { value: 'CustomMetricSeries', label: 'CustomMetricSeries', badge: 'METRIC' },
  { value: 'RecentLogs', label: 'RecentLogs', badge: 'LOGS' },
  { value: 'RecentTraces', label: 'RecentTraces', badge: 'TRACE' },
  { value: 'LatencyHistogram', label: 'LatencyHistogram', badge: 'APM' },
  { value: 'LatencyHeatmap', label: 'LatencyHeatmap', badge: 'APM' },
  { value: 'DependencyBreakdown', label: 'DependencyBreakdown', badge: 'DEPS' },
  { value: 'ExceptionBreakdown', label: 'ExceptionBreakdown', badge: 'ERR' },
  { value: 'ActiveAlerts', label: 'ActiveAlerts', badge: 'ALERT' },
];

export const COL_SPAN_CLASSES: Record<number, string> = {
  2: 'md:col-span-3 xl:col-span-2',
  3: 'md:col-span-6 xl:col-span-3',
  4: 'md:col-span-4 xl:col-span-4',
  5: 'md:col-span-5 xl:col-span-5',
  6: 'md:col-span-6 xl:col-span-6',
  7: 'md:col-span-7 xl:col-span-7',
  8: 'md:col-span-8 xl:col-span-8',
  9: 'md:col-span-8 xl:col-span-9',
  12: 'md:col-span-12 xl:col-span-12',
};

const SENSITIVE_PUBLIC_SOURCES = new Set<WidgetDataSource>([
  'RecentLogs',
  'RecentTraces',
  'ExceptionBreakdown',
  'ActiveAlerts',
  'DependencyBreakdown',
]);

interface ActivePointerDrag {
  id: string;
  title: string;
  type: WidgetType;
  startX: number;
  startY: number;
  offsetX: number;
  offsetY: number;
  width: number;
  height: number;
  x: number;
  y: number;
  started: boolean;
}

function mapSemanticColor(cat: string | undefined, palette: ReturnType<typeof useChartPalette>, fallbackIdx = 0): string {
  const c = (cat || '').toLowerCase();
  if (c === 'green' || c === 'ok') return palette.emerald;
  if (c === 'red' || c === 'error') return palette.rose;
  if (c === 'amber' || c === 'slow') return palette.amber;
  if (c === 'purple') return palette.violet;
  if (c === 'cyan') return palette.cyan;
  if (c === 'blue') return palette.blue;
  return palette.series[fallbackIdx % palette.series.length];
}

export const WidgetVisualization: React.FC<{
  widget: DashboardWidget;
  result?: WidgetQueryResult;
  onInspectTrace?: (id: string) => void;
}> = ({ widget, result, onInspectTrace }) => {
  const palette = useChartPalette();
  const { t } = usePrefs();
  const h = Math.max(165, (widget.h || 2) * 118);

  const option = useMemo(() => {
    if (!result) return null;
    const pts = result.points ?? [];
    const hasSecondary = pts.some((p) => p.secondaryValue != null);
    const baseTooltip = {
      backgroundColor: palette.tooltipBg,
      borderColor: palette.tooltipBorder,
      textStyle: { color: palette.tooltipText, fontSize: 12 },
    };

    switch (widget.type) {
      case 'LineChart':
      case 'AreaChart': {
        if (pts.length === 0) return null;
        const primarySeries = {
          name: widget.title,
          type: 'line',
          smooth: 0.35,
          showSymbol: pts.length < 25,
          symbolSize: 5,
          lineStyle: { width: 2.2, color: palette.blue },
          itemStyle: { color: palette.blue },
          areaStyle:
            widget.type === 'AreaChart'
              ? {
                color: {
                  type: 'linear',
                  x: 0,
                  y: 0,
                  x2: 0,
                  y2: 1,
                  colorStops: [
                    { offset: 0, color: 'rgba(59,130,246,0.32)' },
                    { offset: 1, color: 'rgba(59,130,246,0.02)' },
                  ],
                },
              }
              : undefined,
          data: pts.map((p) => ({ value: p.value, traceId: p.metadata?.traceId })),
        };

        const seriesList: unknown[] = [primarySeries];
        if (hasSecondary) {
          seriesList.push({
            name: 'Secondary',
            type: 'line',
            smooth: 0.35,
            showSymbol: false,
            lineStyle: { width: 2, color: palette.violet, type: 'dashed' },
            itemStyle: { color: palette.violet },
            data: pts.map((p) => p.secondaryValue ?? 0),
          });
        }

        return {
          tooltip: { ...baseTooltip, trigger: 'axis' },
          legend: hasSecondary ? { top: 0, textStyle: { color: palette.muted, fontSize: 10 } } : undefined,
          grid: { top: hasSecondary ? 28 : 16, right: 16, bottom: 24, left: 48 },
          xAxis: {
            type: 'category',
            data: pts.map((p) => p.label),
            axisLabel: { color: palette.muted, fontSize: 10 },
            axisLine: { lineStyle: { color: palette.axisLine } },
            axisTick: { show: false },
          },
          yAxis: {
            type: 'value',
            name: result.unit || '',
            nameTextStyle: { color: palette.muted, fontSize: 10 },
            axisLabel: { color: palette.muted, fontSize: 10 },
            splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
          },
          series: seriesList,
        };
      }

      case 'BarChart':
      case 'StackedBar':
      case 'Histogram':
      case 'TraceTimeline': {
        if (pts.length === 0) return null;
        const isStacked = widget.type === 'StackedBar' && hasSecondary;
        const series: unknown[] = isStacked
          ? [
            {
              name: 'Primary',
              type: 'bar',
              stack: 'total',
              barMaxWidth: 24,
              itemStyle: { color: palette.blue },
              data: pts.map((p) => p.value),
            },
            {
              name: 'Secondary',
              type: 'bar',
              stack: 'total',
              barMaxWidth: 24,
              itemStyle: { color: palette.rose, borderRadius: [4, 4, 0, 0] },
              data: pts.map((p) => p.secondaryValue ?? 0),
            },
          ]
          : [
            {
              name: result.unit ? `${widget.title} (${result.unit})` : widget.title,
              type: 'bar',
              barMaxWidth: widget.type === 'TraceTimeline' ? 20 : 28,
              data: pts.map((p, idx) => ({
                value: p.value,
                traceId: p.metadata?.traceId,
                itemStyle: {
                  color: mapSemanticColor(p.category, palette, idx),
                  borderRadius: [5, 5, 0, 0],
                },
              })),
            },
          ];

        return {
          tooltip: { ...baseTooltip, trigger: 'axis', axisPointer: { type: 'shadow' } },
          legend: isStacked ? { top: 0, textStyle: { color: palette.muted, fontSize: 10 } } : undefined,
          grid: { top: isStacked ? 28 : 16, right: 16, bottom: 26, left: 48 },
          xAxis: {
            type: 'category',
            data: pts.map((p) => (p.label.length > 18 ? `${p.label.slice(0, 18)}…` : p.label)),
            axisLabel: { color: palette.muted, fontSize: 10 },
            axisLine: { lineStyle: { color: palette.axisLine } },
            axisTick: { show: false },
          },
          yAxis: {
            type: 'value',
            name: result.unit || '',
            nameTextStyle: { color: palette.muted, fontSize: 10 },
            axisLabel: { color: palette.muted, fontSize: 10 },
            splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
          },
          series,
        };
      }

      case 'TopN': {
        if (pts.length === 0) return null;
        const reversed = [...pts].reverse();
        return {
          tooltip: { ...baseTooltip, trigger: 'axis', axisPointer: { type: 'shadow' } },
          grid: { top: 8, right: 24, bottom: 18, left: 10, containLabel: true },
          xAxis: {
            type: 'value',
            axisLabel: { color: palette.muted, fontSize: 10 },
            splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
          },
          yAxis: {
            type: 'category',
            data: reversed.map((p) => (p.label.length > 30 ? `${p.label.slice(0, 30)}…` : p.label)),
            axisLabel: { color: palette.text, fontSize: 11, fontFamily: 'monospace' },
            axisLine: { lineStyle: { color: palette.axisLine } },
            axisTick: { show: false },
          },
          series: [
            {
              name: result.unit || widget.title,
              type: 'bar',
              barMaxWidth: 16,
              data: reversed.map((p, idx) => ({
                value: p.value,
                itemStyle: {
                  color: mapSemanticColor(p.category, palette, idx),
                  borderRadius: [0, 5, 5, 0],
                },
              })),
            },
          ],
        };
      }

      case 'PieChart':
      case 'DonutChart': {
        if (pts.length === 0) return null;
        const isDonut = widget.type === 'DonutChart';
        return {
          tooltip: { ...baseTooltip, trigger: 'item' },
          legend: {
            bottom: 0,
            icon: 'circle',
            itemWidth: 8,
            itemHeight: 8,
            textStyle: { color: palette.muted, fontSize: 10 },
          },
          title: isDonut
            ? {
              text: formatCompact(result.primaryValue),
              subtext: result.unit || '',
              left: 'center',
              top: '35%',
              itemGap: 2,
              textStyle: { color: palette.text, fontSize: 20, fontWeight: 700 },
              subtextStyle: { color: palette.muted, fontSize: 10 },
            }
            : undefined,
          series: [
            {
              type: 'pie',
              radius: isDonut ? ['54%', '76%'] : ['0%', '72%'],
              center: ['50%', '43%'],
              padAngle: isDonut ? 3 : 1,
              itemStyle: { borderRadius: 5 },
              label: { show: false },
              data: pts.map((p, idx) => ({
                name: p.label,
                value: p.value,
                itemStyle: { color: mapSemanticColor(p.category, palette, idx) },
              })),
            },
          ],
        };
      }

      case 'Gauge': {
        const val = Number((result.primaryValue ?? pts[pts.length - 1]?.value ?? 0).toFixed(1));
        const unit = result.unit || '';
        const max = unit === '%' ? 100 : Math.max(100, Math.ceil(val * 1.4));
        const col =
          widget.criticalThreshold != null && val >= widget.criticalThreshold
            ? palette.rose
            : widget.warningThreshold != null && val >= widget.warningThreshold
              ? palette.amber
              : palette.emerald;
        return {
          series: [
            {
              type: 'gauge',
              startAngle: 210,
              endAngle: -30,
              min: 0,
              max,
              center: ['50%', '56%'],
              radius: '94%',
              progress: { show: true, width: 10, roundCap: true, itemStyle: { color: col } },
              pointer: { show: false },
              axisLine: { roundCap: true, lineStyle: { width: 10, color: [[1, palette.gridLine]] } },
              axisTick: { show: false },
              splitLine: { show: false },
              axisLabel: { show: false },
              detail: {
                fontSize: 22,
                fontWeight: 700,
                color: palette.text,
                offsetCenter: [0, '0%'],
                formatter: `{value}${unit}`,
              },
              data: [{ value: val }],
            },
          ],
        };
      }

      case 'Heatmap': {
        if (pts.length === 0) return null;
        const slices = pts.slice(0, 12);
        const xLabels = slices.map((p) => p.label);
        const yLabels = ['<50ms', 'Mid', 'Slow'];
        const matrix: Array<[number, number, number]> = [];
        let maxVal = 1;
        slices.forEach((p, xIdx) => {
          const fast = Number(p.value ?? 0);
          const mid = Number(p.secondaryValue ?? 0);
          const slow = Number(p.metadata?.slow ?? 0);
          maxVal = Math.max(maxVal, fast, mid, slow);
          matrix.push([xIdx, 0, fast], [xIdx, 1, mid], [xIdx, 2, slow]);
        });
        return {
          tooltip: { ...baseTooltip, position: 'top' },
          grid: { top: 12, right: 16, bottom: 28, left: 48 },
          xAxis: {
            type: 'category',
            data: xLabels,
            axisLabel: { color: palette.muted, fontSize: 10 },
          },
          yAxis: {
            type: 'category',
            data: yLabels,
            axisLabel: { color: palette.muted, fontSize: 10 },
          },
          visualMap: {
            min: 0,
            max: maxVal,
            show: false,
            inRange: { color: ['#0f172a', '#1d4ed8', '#06b6d4', '#f59e0b', '#f43f5e'] },
          },
          series: [
            {
              type: 'heatmap',
              data: matrix,
              label: { show: true, color: '#fff', fontSize: 10 },
            },
          ],
        };
      }

      default:
        return null;
    }
  }, [widget, result, palette]);

  if (!result) {
    return <div className="flex items-center justify-center py-10 text-xs text-ink-muted">{t('Loading')}</div>;
  }

  if (widget.type === 'StatPanel') {
    const pts = result.points ?? [];
    if (pts.length === 0) {
      return <div className="p-6 text-center text-xs text-ink-muted">{t('NoData')}</div>;
    }
    return (
      <div className="grid grid-cols-2 sm:grid-cols-3 lg:grid-cols-6 gap-2.5 p-3">
        {pts.map((p, idx) => (
          <div key={`${p.label}-${idx}`} className="rounded-lg border border-borderc-subtle bg-surface-2/70 p-2.5">
            <div className="text-[10px] font-medium uppercase tracking-wider text-ink-muted truncate">
              {p.label}
            </div>
            <div className="mt-1 font-mono text-lg font-bold tabular-nums text-ink-primary">
              {p.category === 'ms'
                ? formatDuration(p.value)
                : Number.isInteger(p.value)
                  ? formatCompact(p.value)
                  : p.value.toFixed(2)}
              {p.category && p.category !== 'ms' && p.category !== 'count' && (
                <span className="ms-1 text-[11px] font-normal text-ink-muted">{p.category}</span>
              )}
            </div>
          </div>
        ))}
      </div>
    );
  }

  if (widget.type === 'KpiCard') {
    const val = result.primaryValue ?? 0;
    const unit = result.unit || '';
    return (
      <div className="flex flex-col justify-center h-full px-4 py-4">
        <div className="text-3xl font-bold tracking-tight tabular-nums text-ink-primary">
          {Number.isInteger(val) ? formatCompact(val) : val.toFixed(2)}
          {unit && <span className="ms-1 text-base font-medium text-ink-muted">{unit}</span>}
        </div>
        {result.summary && <div className="mt-1.5 text-xs text-ink-secondary">{result.summary}</div>}
      </div>
    );
  }

  if (widget.type === 'DataTable' || widget.type === 'LogStream') {
    const rows = result.rows ?? [];
    const cols = result.columns?.length ? result.columns : rows[0] ? Object.keys(rows[0]) : [];
    if (rows.length === 0) {
      return <div className="p-6 text-center text-xs text-ink-muted">{t('NoData')}</div>;
    }
    return (
      <div className="overflow-auto max-h-[260px]">
        <table className="rl-table">
          <thead>
            <tr>
              {cols.map((c) => (
                <th key={c}>{c}</th>
              ))}
            </tr>
          </thead>
          <tbody>
            {rows.map((r, idx) => (
              <tr
                key={idx}
                onClick={() => {
                  const tid = r.TraceId || r.traceId;
                  if (tid && onInspectTrace) onInspectTrace(tid);
                }}
                className={onInspectTrace && (r.TraceId || r.traceId) ? 'cursor-pointer' : ''}
              >
                {cols.map((c) => (
                  <td key={c} className="font-mono text-[11px] max-w-[260px] truncate">
                    {c.toLowerCase().includes('severity') ? (
                      <Badge tone={severityTone(r[c])}>{r[c]}</Badge>
                    ) : (
                      r[c] ?? '—'
                    )}
                  </td>
                ))}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    );
  }

  if (option) {
    return (
      <div className="p-2.5">
        <EChart
          option={option}
          height={h}
          onClick={(params) => {
            const d = params.data as { traceId?: string } | undefined;
            if (d?.traceId && onInspectTrace) onInspectTrace(d.traceId);
          }}
        />
      </div>
    );
  }

  return <div className="p-6 text-center text-xs text-ink-muted">{t('NoData')}</div>;
};

export const DashboardsView: React.FC<DashboardsViewProps> = ({
  filters,
  refreshTick,
  onInspectTrace,
  onNotify,
}) => {
  const { t } = usePrefs();
  const cfg = getBootConfig();
  const [dashboards, setDashboards] = useState<DashboardDefinition[]>([]);
  const [activeId, setActiveId] = useState<string>('');
  const [editMode, setEditMode] = useState(false);
  const [widgetResults, setWidgetResults] = useState<Record<string, WidgetQueryResult>>({});
  const [activeDrag, setActiveDrag] = useState<ActivePointerDrag | null>(null);
  const [modalWidget, setModalWidget] = useState<DashboardWidget | null>(null);
  const [creatingDash, setCreatingDash] = useState(false);
  const [newDashName, setNewDashName] = useState('');
  const [shareOpen, setShareOpen] = useState(false);
  const [shareBusy, setShareBusy] = useState(false);
  const [shareExpireHours, setShareExpireHours] = useState<string>('0');
  const [shareMaxRange, setShareMaxRange] = useState<string>('24h');
  const [shareAllowRange, setShareAllowRange] = useState<boolean>(true);
  const importRef = useRef<HTMLInputElement | null>(null);

  // Refs powering 60fps FLIP real-time layout animation while dragging or resizing cards
  const cardRefs = useRef<Map<string, HTMLDivElement>>(new Map());
  const flipSnapshotRef = useRef<Map<string, DOMRect> | null>(null);
  const lastSwapRef = useRef<{ targetId: string; at: number }>({ targetId: '', at: 0 });
  const dragRef = useRef<ActivePointerDrag | null>(null);
  dragRef.current = activeDrag;

  const [dashLoading, setDashLoading] = useState(true);
  const [dashError, setDashError] = useState<string | null>(null);

  const loadDashboards = useCallback(async () => {
    setDashLoading(true);
    try {
      const list = await apiGet<DashboardDefinition[]>('/api/dashboards');
      setDashboards(list);
      setDashError(null);
      setActiveId((prev) => (prev && list.some((d) => d.id === prev) ? prev : list[0]?.id ?? ''));
    } catch (e) {
      if (!isAbortError(e)) {
        const msg = formatApiError(e, 'Failed to load dashboards');
        setDashError(msg);
        onNotify(msg, 'error');
      }
    } finally {
      setDashLoading(false);
    }
  }, [onNotify]);

  useEffect(() => {
    loadDashboards();
  }, [loadDashboards]);

  useEffect(() => {
    if (!modalWidget && !creatingDash && !shareOpen) return;
    const onEsc = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        setModalWidget(null);
        setCreatingDash(false);
        setShareOpen(false);
      }
    };
    window.addEventListener('keydown', onEsc);
    return () => window.removeEventListener('keydown', onEsc);
  }, [modalWidget, creatingDash, shareOpen]);

  const activeDashboard = useMemo(
    () => dashboards.find((d) => d.id === activeId) ?? dashboards[0] ?? null,
    [dashboards, activeId]
  );

  // Signature of widget order & widths triggers FLIP smooth layout transitions immediately on reorder/resize
  const layoutKey = useMemo(
    () => (activeDashboard ? activeDashboard.widgets.map((w) => `${w.id}:${w.w}`).join('|') : ''),
    [activeDashboard]
  );

  const captureFlipSnapshot = useCallback(() => {
    const map = new Map<string, DOMRect>();
    cardRefs.current.forEach((el, id) => {
      map.set(id, el.getBoundingClientRect());
    });
    flipSnapshotRef.current = map;
  }, []);

  useLayoutEffect(() => {
    const prevRects = flipSnapshotRef.current;
    if (!prevRects) return;
    flipSnapshotRef.current = null;

    cardRefs.current.forEach((el, id) => {
      const prev = prevRects.get(id);
      if (!prev) return;
      const next = el.getBoundingClientRect();
      const dx = prev.left - next.left;
      const dy = prev.top - next.top;
      if (Math.abs(dx) < 1 && Math.abs(dy) < 1) return;

      el.style.transition = 'none';
      el.style.transform = `translate3d(${dx}px, ${dy}px, 0)`;
      // Force synchronous reflow so the browser commits the inverted transform before animating back
      void el.getBoundingClientRect();
      el.style.transition = 'transform 240ms cubic-bezier(0.22, 1, 0.36, 1)';
      el.style.transform = 'translate3d(0, 0, 0)';

      window.setTimeout(() => {
        if (el) {
          el.style.transition = '';
          el.style.transform = '';
        }
      }, 260);
    });
  }, [layoutKey]);

  // Execute live backend queries for every widget on the active dashboard with active time bounds
  useEffect(() => {
    if (!activeDashboard) return;
    let cancelled = false;
    const gParams = globalFilterParams(filters);
    const bounds = resolveFilterBounds(filters);

    Promise.all(
      activeDashboard.widgets.map(async (w) => {
        try {
          const res = await apiMutate<WidgetQueryResult>('POST', '/api/dashboards/query', {
            dataSource: w.dataSource,
            widgetType: w.type,
            metricName: w.metricName || '',
            category: w.category || '',
            limit: w.limit || 12,
            serviceName: gParams.service || '',
            environment: gParams.env || '',
            instanceId: gParams.instance || '',
            fromUtc: bounds.fromUtc,
            toUtc: bounds.toUtc,
          });
          return [w.id, res] as const;
        } catch {
          return [w.id, undefined] as const;
        }
      })
    ).then((pairs) => {
      if (cancelled) return;
      const next: Record<string, WidgetQueryResult> = {};
      for (const [id, res] of pairs) {
        if (res) next[id] = res;
      }
      setWidgetResults(next);
    });

    return () => {
      cancelled = true;
    };
  }, [activeDashboard, filters, refreshTick]);

  const updateActive = (updater: (d: DashboardDefinition) => DashboardDefinition) => {
    if (!activeDashboard) return;
    setDashboards((prev) => prev.map((d) => (d.id === activeDashboard.id ? updater(d) : d)));
  };

  const saveDashboard = async (dashToSave = activeDashboard) => {
    if (!dashToSave) return;
    try {
      const saved = await apiMutate<DashboardDefinition>(
        'PUT',
        `/api/dashboards/${encodeURIComponent(dashToSave.id)}`,
        dashToSave
      );
      setDashboards((prev) => prev.map((d) => (d.id === saved.id ? saved : d)));
      onNotify(t('SavedMsg'), 'ok');
    } catch (e) {
      onNotify(e instanceof Error ? e.message : 'Save failed', 'error');
    }
  };

  const createDashboard = async () => {
    if (!newDashName.trim()) return;
    try {
      const created = await apiMutate<DashboardDefinition>('POST', '/api/dashboards', {
        id: `dash-${Date.now()}`,
        name: newDashName.trim(),
        widgets: [
          {
            id: `w-${Date.now()}-1`,
            title: t('Overview'),
            type: 'StatPanel',
            dataSource: 'OverviewKpis',
            x: 0,
            y: 0,
            w: 12,
            h: 1,
          },
          {
            id: `w-${Date.now()}-2`,
            title: t('AvgLatency'),
            type: 'AreaChart',
            dataSource: 'LatencySeries',
            x: 0,
            y: 1,
            w: 12,
            h: 2,
          },
        ],
      });
      setDashboards((prev) => [...prev, created]);
      setActiveId(created.id);
      setNewDashName('');
      setCreatingDash(false);
      setEditMode(true);
      onNotify(t('SavedMsg'), 'ok');
    } catch (e) {
      onNotify(e instanceof Error ? e.message : 'Create failed', 'error');
    }
  };

  const duplicateDashboard = async () => {
    if (!activeDashboard) return;
    const copy: DashboardDefinition = {
      ...activeDashboard,
      id: `dash-${Date.now()}`,
      name: `${activeDashboard.name} (${t('Duplicate')})`,
      isDefault: false,
      widgets: activeDashboard.widgets.map((w, i) => ({ ...w, id: `w-${Date.now()}-${i}` })),
    };
    try {
      const saved = await apiMutate<DashboardDefinition>('POST', '/api/dashboards', copy);
      setDashboards((prev) => [...prev, saved]);
      setActiveId(saved.id);
      onNotify(t('SavedMsg'), 'ok');
    } catch (e) {
      onNotify(e instanceof Error ? e.message : 'Duplicate failed', 'error');
    }
  };

  const deleteDashboard = async () => {
    if (!activeDashboard) return;
    try {
      await apiMutate('DELETE', `/api/dashboards/${encodeURIComponent(activeDashboard.id)}`);
      const remaining = dashboards.filter((d) => d.id !== activeDashboard.id);
      setDashboards(remaining);
      setActiveId(remaining[0]?.id ?? '');
      onNotify(t('DashboardDeleted'), 'info');
    } catch (e) {
      onNotify(e instanceof Error ? e.message : 'Delete failed', 'error');
    }
  };

  const exportJson = () => {
    if (!activeDashboard) return;
    const blob = new Blob([JSON.stringify(activeDashboard, null, 2)], { type: 'application/json' });
    const a = document.createElement('a');
    a.href = URL.createObjectURL(blob);
    a.download = `${activeDashboard.id}.json`;
    a.click();
    URL.revokeObjectURL(a.href);
  };

  const importJson = async (file: File) => {
    try {
      const parsed = JSON.parse(await file.text()) as DashboardDefinition;
      parsed.id = `dash-${Date.now()}`;
      parsed.isDefault = false;
      const saved = await apiMutate<DashboardDefinition>('POST', '/api/dashboards', parsed);
      setDashboards((prev) => [...prev, saved]);
      setActiveId(saved.id);
      onNotify(t('SavedMsg'), 'ok');
    } catch {
      onNotify(t('InvalidJsonFile'), 'error');
    }
  };

  // Live pointer-driven drag-and-drop: swaps cards immediately while dragging with 60fps FLIP reflow
  const startWidgetDrag = (e: React.PointerEvent, w: DashboardWidget) => {
    if (!editMode || e.button !== 0) return;
    const cardEl = cardRefs.current.get(w.id);
    if (!cardEl) return;
    const rect = cardEl.getBoundingClientRect();

    setActiveDrag({
      id: w.id,
      title: w.title,
      type: w.type,
      startX: e.clientX,
      startY: e.clientY,
      offsetX: e.clientX - rect.left,
      offsetY: e.clientY - rect.top,
      width: rect.width,
      height: Math.min(rect.height, 260),
      x: rect.left,
      y: rect.top,
      started: false,
    });
  };

  useEffect(() => {
    if (!activeDrag) return;

    const onMove = (e: PointerEvent) => {
      const cur = dragRef.current;
      if (!cur) return;

      const movedDist = Math.hypot(e.clientX - cur.startX, e.clientY - cur.startY);
      const started = cur.started || movedDist > 4;
      if (!started) return;

      setActiveDrag((prev) =>
        prev
          ? {
            ...prev,
            started: true,
            x: e.clientX - prev.offsetX,
            y: e.clientY - prev.offsetY,
          }
          : null
      );

      // Hit-test pointer position against sibling widget cards and swap LIVE
      const now = performance.now();
      let hoveredId: string | null = null;
      cardRefs.current.forEach((el, id) => {
        if (id === cur.id) return;
        const r = el.getBoundingClientRect();
        if (e.clientX >= r.left && e.clientX <= r.right && e.clientY >= r.top && e.clientY <= r.bottom) {
          hoveredId = id;
        }
      });

      if (hoveredId) {
        const targetId = hoveredId;
        const targetDashId = activeDashboard?.id;
        if (!targetDashId) return;
        if (lastSwapRef.current.targetId === targetId && now - lastSwapRef.current.at < 150) {
          return;
        }
        lastSwapRef.current = { targetId, at: now };
        captureFlipSnapshot();
        setDashboards((prev) =>
          prev.map((d) => {
            if (d.id !== targetDashId) return d;
            const list = [...d.widgets];
            const fromIdx = list.findIndex((x) => x.id === cur.id);
            const toIdx = list.findIndex((x) => x.id === targetId);
            if (fromIdx < 0 || toIdx < 0 || fromIdx === toIdx) return d;
            const [moved] = list.splice(fromIdx, 1);
            list.splice(toIdx, 0, moved);
            return { ...d, widgets: list };
          })
        );
      }
    };

    const onEnd = () => {
      setActiveDrag(null);
      lastSwapRef.current = { targetId: '', at: 0 };
    };

    window.addEventListener('pointermove', onMove);
    window.addEventListener('pointerup', onEnd);
    window.addEventListener('pointercancel', onEnd);
    return () => {
      window.removeEventListener('pointermove', onMove);
      window.removeEventListener('pointerup', onEnd);
      window.removeEventListener('pointercancel', onEnd);
    };
  }, [activeDrag !== null, activeDashboard?.id, captureFlipSnapshot]);

  const openShareModal = () => {
    if (!activeDashboard) return;
    setShareMaxRange(activeDashboard.publicMaxTimeRange || '24h');
    setShareAllowRange(activeDashboard.publicAllowTimeRangeSelection !== false);
    setShareExpireHours('0');
    setShareOpen(true);
  };

  const applyPublicShare = async (enabled: boolean, rotateToken = false) => {
    if (!activeDashboard) return;
    setShareBusy(true);
    try {
      const hours = Number(shareExpireHours);
      const res = await apiMutate<DashboardShareResponse>(
        'POST',
        `/api/dashboards/${encodeURIComponent(activeDashboard.id)}/share`,
        {
          enabled,
          expiresInHours: hours > 0 ? hours : 0,
          maxTimeRange: shareMaxRange,
          allowTimeRangeSelection: shareAllowRange,
          rotateToken,
        }
      );
      setDashboards((prev) =>
        prev.map((d) =>
          d.id === res.id
            ? {
              ...d,
              isPublic: res.isPublic,
              publicToken: res.publicToken,
              publicExpiresAtUtc: res.publicExpiresAtUtc,
              publicMaxTimeRange: res.publicMaxTimeRange,
              publicAllowTimeRangeSelection: res.publicAllowTimeRangeSelection,
            }
            : d
        )
      );
      onNotify(t('SavedMsg'), 'ok');
    } catch (e) {
      onNotify(e instanceof Error ? e.message : 'Share update failed', 'error');
    } finally {
      setShareBusy(false);
    }
  };

  const fullPublicUrl = useMemo(() => {
    if (!activeDashboard?.isPublic || !activeDashboard.publicToken) return '';
    const prefix = cfg.routePrefix.replace(/\/$/, '');
    return `${window.location.origin}${prefix}/public/${activeDashboard.publicToken}`;
  }, [activeDashboard, cfg.routePrefix]);

  const sensitiveWidgetCount = useMemo(
    () => (activeDashboard ? activeDashboard.widgets.filter((w) => SENSITIVE_PUBLIC_SOURCES.has(w.dataSource)).length : 0),
    [activeDashboard]
  );

  const saveWidgetDraft = () => {
    if (!modalWidget || !activeDashboard) return;
    updateActive((d) => {
      const exists = d.widgets.some((w) => w.id === modalWidget.id);
      return {
        ...d,
        widgets: exists
          ? d.widgets.map((w) => (w.id === modalWidget.id ? modalWidget : w))
          : [...d.widgets, modalWidget],
      };
    });
    setModalWidget(null);
  };

  if (dashError && dashboards.length === 0) {
    return (
      <div className="rl-panel">
        <ErrorState error={dashError} onRetry={() => void loadDashboards()} />
      </div>
    );
  }

  if (dashLoading && dashboards.length === 0) {
    return (
      <div className="rl-panel">
        <LoadingState />
      </div>
    );
  }

  return (
    <div className="space-y-4">
      {/* Toolbar */}
      <div className="rl-panel p-3 flex flex-wrap items-center justify-between gap-2.5">
        <div className="flex flex-wrap items-center gap-1.5">
          {dashboards.map((d) => (
            <button
              key={d.id}
              type="button"
              onClick={() => setActiveId(d.id)}
              className={`inline-flex items-center gap-1.5 rounded-lg px-3 py-1.5 text-xs font-medium transition-all ${d.id === activeDashboard?.id
                ? 'bg-brand text-white shadow-sm'
                : 'bg-surface-2 text-ink-secondary hover:text-ink-primary hover:bg-surface-3'
                }`}
            >
              <span>{d.name}</span>
              {d.isPublic && (
                <span
                  className={`h-1.5 w-1.5 rounded-full ${d.id === activeDashboard?.id ? 'bg-emerald-300' : 'bg-emerald-500'}`}
                  title={t('PublicBadge')}
                />
              )}
            </button>
          ))}
          {hasRolePermission('Admin') && (
            <button type="button" className="rl-btn" onClick={() => setCreatingDash(true)}>
              <Plus className="h-3.5 w-3.5" /> {t('NewDashboard')}
            </button>
          )}
        </div>

        <div className="flex flex-wrap items-center gap-1.5">
          {hasRolePermission('Admin') && (
            <button
              type="button"
              className={editMode ? 'rl-btn-primary' : 'rl-btn'}
              onClick={() => setEditMode((e) => !e)}
            >
              <Edit3 className="h-3.5 w-3.5" />
              {editMode ? t('DoneEditing') : t('EditMode')}
            </button>
          )}

          {hasRolePermission('Admin') && editMode && (
            <>
              <button
                type="button"
                className="rl-btn"
                onClick={() =>
                  setModalWidget({
                    id: `w-${Date.now()}`,
                    title: t('NewWidget'),
                    type: 'AreaChart',
                    dataSource: 'LatencySeries',
                    x: 0,
                    y: 0,
                    w: 6,
                    h: 2,
                    limit: 12,
                  })
                }
              >
                <Plus className="h-3.5 w-3.5" /> {t('AddWidget')}
              </button>
              <button type="button" className="rl-btn-primary" onClick={() => saveDashboard()}>
                <Save className="h-3.5 w-3.5" /> {t('SaveDashboard')}
              </button>
            </>
          )}

          {hasRolePermission('Admin') && cfg.publicDashboardsEnabled !== false && activeDashboard && (
            <button
              type="button"
              className={`rl-btn ${activeDashboard.isPublic ? 'border-emerald-500/45 bg-emerald-500/12 text-emerald-700 dark:text-emerald-400' : ''}`}
              onClick={openShareModal}
            >
              <Globe className="h-3.5 w-3.5" />
              {t('SharePublic')}
              {activeDashboard.isPublic && <span className="h-1.5 w-1.5 rounded-full bg-emerald-500" />}
            </button>
          )}

          {hasRolePermission('Admin') && (
            <button type="button" className="rl-btn h-8 w-8 px-0" onClick={duplicateDashboard} title={t('Duplicate')}>
              <Copy className="h-3.5 w-3.5" />
            </button>
          )}
          <button type="button" className="rl-btn h-8 w-8 px-0" onClick={exportJson} title={t('ExportDashJson')}>
            <Download className="h-3.5 w-3.5" />
          </button>
          {hasRolePermission('Admin') && (
            <button
              type="button"
              className="rl-btn h-8 w-8 px-0"
              onClick={() => importRef.current?.click()}
              title={t('ImportJson')}
            >
              <Upload className="h-3.5 w-3.5" />
            </button>
          )}
          <input
            ref={importRef}
            type="file"
            accept="application/json"
            className="hidden"
            onChange={(e) => {
              const f = e.target.files?.[0];
              if (f) importJson(f);
              e.target.value = '';
            }}
          />
          {hasRolePermission('Admin') && activeDashboard && !activeDashboard.isDefault && (
            <button type="button" className="rl-btn-danger h-8 w-8 px-0" onClick={deleteDashboard} title={t('Delete')}>
              <Trash2 className="h-3.5 w-3.5" />
            </button>
          )}
        </div>
      </div>

      {/* Edit Mode Hint Banner */}
      {editMode && activeDashboard && activeDashboard.widgets.length > 1 && (
        <div className="flex items-center justify-between gap-2 rounded-xl border border-brand/30 bg-brand-soft px-3.5 py-2 text-xs text-brand">
          <span className="flex items-center gap-2 font-medium">
            <GripVertical className="h-4 w-4 shrink-0" />
            {t('DragToReorderHint')}
          </span>
          <span className="text-[11px] opacity-80 hidden sm:inline">{t('SaveDashboard')}</span>
        </div>
      )}

      {/* 12-Column Responsive Widget Grid with Live FLIP Reordering */}
      {activeDashboard && activeDashboard.widgets.length > 0 ? (
        <div className={`grid grid-cols-1 md:grid-cols-12 gap-4 ${activeDrag?.started ? 'select-none' : ''}`}>
          {activeDashboard.widgets.map((w) => {
            const spanCls = COL_SPAN_CLASSES[w.w] ?? 'md:col-span-6 xl:col-span-6';
            const isBeingDragged = Boolean(activeDrag?.started && activeDrag.id === w.id);
            return (
              <div
                key={w.id}
                ref={(el) => {
                  if (el) cardRefs.current.set(w.id, el);
                  else cardRefs.current.delete(w.id);
                }}
                className={`rl-panel flex flex-col overflow-hidden ${spanCls} ${isBeingDragged
                  ? 'border-2 border-dashed border-brand/70 bg-brand-soft/30 ring-2 ring-brand/25'
                  : editMode
                    ? 'ring-1 ring-brand/35 hover:ring-brand/60'
                    : ''
                  }`}
              >
                <div
                  onPointerDown={(e) => startWidgetDrag(e, w)}
                  className={`rl-panel-header py-2.5 ${editMode ? 'cursor-grab active:cursor-grabbing touch-none select-none' : ''}`}
                >
                  <div className="flex items-center gap-2 min-w-0">
                    {editMode && <GripVertical className="h-4 w-4 text-brand shrink-0" />}
                    <span className="truncate text-xs font-semibold text-ink-primary">{w.title}</span>
                    <Badge tone="neutral">{w.type}</Badge>
                  </div>
                  {editMode && (
                    <div
                      className="flex items-center gap-1 shrink-0"
                      onPointerDown={(e) => e.stopPropagation()}
                    >
                      <SelectDropdown
                        size="xs"
                        align="end"
                        searchable={false}
                        value={String(w.w)}
                        onChange={(v) => {
                          const nw = Number(v);
                          captureFlipSnapshot();
                          updateActive((d) => ({
                            ...d,
                            widgets: d.widgets.map((x) => (x.id === w.id ? { ...x, w: nw } : x)),
                          }));
                        }}
                        options={[3, 4, 6, 8, 12].map((cols) => ({
                          value: String(cols),
                          label: `${cols}/12`,
                        }))}
                        minMenuWidth={88}
                      />
                      <button
                        type="button"
                        className="rl-btn h-6 px-2 text-[10px]"
                        onClick={() => setModalWidget({ ...w })}
                      >
                        {t('Edit')}
                      </button>
                      <button
                        type="button"
                        className="rl-btn-danger h-6 w-6 px-0"
                        onClick={() => {
                          captureFlipSnapshot();
                          updateActive((d) => ({
                            ...d,
                            widgets: d.widgets.filter((x) => x.id !== w.id),
                          }));
                        }}
                      >
                        <X className="h-3 w-3" />
                      </button>
                    </div>
                  )}
                </div>
                <div className={`flex-1 transition-opacity duration-150 ${isBeingDragged ? 'opacity-20 pointer-events-none' : ''}`}>
                  <WidgetVisualization
                    widget={w}
                    result={widgetResults[w.id]}
                    onInspectTrace={onInspectTrace}
                  />
                </div>
              </div>
            );
          })}
        </div>
      ) : (
        <div className="rl-panel">
          <EmptyState icon={<LayoutGrid className="h-5 w-5" />} title={t('NoData')} />
        </div>
      )}

      {/* Floating Elevated Drag Preview Following Cursor */}
      {activeDrag?.started && (
        <div
          className="pointer-events-none fixed left-0 top-0 z-50 rounded-xl border-2 border-brand bg-surface-1/95 shadow-elevated backdrop-blur-md overflow-hidden"
          style={{
            width: `${activeDrag.width}px`,
            transform: `translate3d(${activeDrag.x}px, ${activeDrag.y}px, 0) scale(1.02)`,
            transformOrigin: 'top left',
          }}
        >
          <div className="rl-panel-header bg-brand-soft/60 py-2.5">
            <div className="flex items-center gap-2 min-w-0">
              <GripVertical className="h-4 w-4 text-brand shrink-0" />
              <span className="truncate text-xs font-semibold text-ink-primary">{activeDrag.title}</span>
              <Badge tone="info">{activeDrag.type}</Badge>
            </div>
          </div>
          <div className="px-4 py-6 text-center text-[11px] font-medium text-ink-muted">
            {t('DragToReorderHint')}
          </div>
        </div>
      )}

      {/* Hardened Public Dashboard Share Right Slide-Over Drawer */}
      <SlideOverDrawer
        open={Boolean(shareOpen && activeDashboard)}
        onClose={() => setShareOpen(false)}
        closeDisabled={shareBusy}
        size="md"
        icon={<ShieldCheck className="h-4 w-4" />}
        title={activeDashboard ? `${t('PublicDashboard')} — ${activeDashboard.name}` : t('PublicDashboard')}
        subtitle={t('PublicShareDesc')}
        footer={
          activeDashboard ? (
            <div className="flex justify-end gap-2">
              <button type="button" className="rl-btn h-8 px-3 text-xs" onClick={() => setShareOpen(false)}>
                {t('Close')}
              </button>
              <button
                type="button"
                disabled={shareBusy}
                className="rl-btn-primary h-8 px-4 text-xs"
                onClick={() => applyPublicShare(true, false)}
              >
                <Globe className="h-3.5 w-3.5" />
                {activeDashboard.isPublic ? t('Save') : t('EnablePublicSharing')}
              </button>
            </div>
          ) : null
        }
      >
        {activeDashboard && (
          <div className="space-y-4 text-xs">
            {sensitiveWidgetCount > 0 && (
              <div className="flex items-start gap-2.5 rounded-xl border border-amber-500/35 bg-amber-500/10 p-3 text-amber-800 dark:text-amber-300">
                <AlertTriangle className="h-4 w-4 shrink-0 mt-0.5" />
                <span>
                  <strong>{sensitiveWidgetCount}</strong> {t('SensitiveWidgetsHidden')}
                </span>
              </div>
            )}

            <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
              <div className="space-y-1">
                <span className="block text-[11px] font-medium text-ink-muted">{t('ExpirationLabel')}</span>
                <SelectDropdown
                  size="md"
                  searchable={false}
                  value={shareExpireHours}
                  onChange={setShareExpireHours}
                  options={[
                    { value: '0', label: t('ExpireNever') },
                    { value: '24', label: t('Expire24h') },
                    { value: '168', label: t('Expire7d') },
                    { value: '720', label: t('Expire30d') },
                  ]}
                  className="w-full"
                  minMenuWidth={180}
                />
              </div>
              <div className="space-y-1">
                <span className="block text-[11px] font-medium text-ink-muted">{t('MaxPublicWindow')}</span>
                <SelectDropdown
                  size="md"
                  searchable={false}
                  value={shareMaxRange}
                  onChange={setShareMaxRange}
                  options={[
                    { value: '15m', label: t('Range15m') },
                    { value: '1h', label: t('Range1h') },
                    { value: '6h', label: t('Range6h') },
                    { value: '24h', label: t('Range24h') },
                    { value: '7d', label: t('Range7d') },
                  ]}
                  className="w-full"
                  minMenuWidth={180}
                />
              </div>
            </div>

            <label className="flex items-center gap-2.5 cursor-pointer select-none">
              <Checkbox
                checked={shareAllowRange}
                onChange={() => setShareAllowRange((v) => !v)}
                ariaLabel={t('AllowPublicRangeSelect')}
              />
              <span className="text-ink-primary">{t('AllowPublicRangeSelect')}</span>
            </label>

            {activeDashboard.isPublic && fullPublicUrl && (
              <div className="space-y-2 rounded-xl border border-emerald-500/35 bg-emerald-500/[0.06] p-3.5">
                <div className="flex items-center justify-between">
                  <span className="inline-flex items-center gap-1.5 text-[11px] font-semibold text-emerald-700 dark:text-emerald-400">
                    <Link2 className="h-3.5 w-3.5" />
                    {t('PublicLinkLabel')}
                  </span>
                  {activeDashboard.publicExpiresAtUtc && (
                    <span className="font-mono text-[10px] text-ink-muted">
                      Exp: {new Date(activeDashboard.publicExpiresAtUtc).toLocaleString()}
                    </span>
                  )}
                </div>
                <div className="flex items-center gap-2">
                  <input
                    type="text"
                    readOnly
                    value={fullPublicUrl}
                    className="rl-input flex-1 font-mono text-[11px]"
                    onFocus={(e) => e.currentTarget.select()}
                  />
                  <button
                    type="button"
                    className="rl-btn"
                    onClick={async () => {
                      await copyToClipboard(fullPublicUrl);
                      onNotify(t('CopiedToClipboard'), 'ok');
                    }}
                  >
                    <Copy className="h-3.5 w-3.5" /> {t('CopyLink')}
                  </button>
                </div>
                <div className="flex flex-wrap items-center gap-2 pt-1">
                  <a
                    href={fullPublicUrl}
                    target="_blank"
                    rel="noopener noreferrer"
                    className="rl-btn h-7 text-[11px]"
                  >
                    <ExternalLink className="h-3 w-3" /> {t('OpenPublicPage')}
                  </a>
                  <button
                    type="button"
                    disabled={shareBusy}
                    className="rl-btn h-7 text-[11px]"
                    onClick={() => applyPublicShare(true, true)}
                  >
                    <RefreshCw className="h-3 w-3" /> {t('RotateToken')}
                  </button>
                  <button
                    type="button"
                    disabled={shareBusy}
                    className="rl-btn-danger h-7 text-[11px] ms-auto"
                    onClick={() => applyPublicShare(false, false)}
                  >
                    {t('RevokePublic')}
                  </button>
                </div>
              </div>
            )}
          </div>
        )}
      </SlideOverDrawer>

      {/* New Dashboard Right Slide-Over Drawer */}
      <SlideOverDrawer
        open={creatingDash}
        onClose={() => setCreatingDash(false)}
        size="sm"
        icon={<LayoutGrid className="h-4 w-4" />}
        title={t('NewDashboard')}
        footer={
          <div className="flex justify-end gap-2">
            <button type="button" className="rl-btn h-8 px-3 text-xs" onClick={() => setCreatingDash(false)}>
              {t('Cancel')}
            </button>
            <button type="button" className="rl-btn-primary h-8 px-4 text-xs" onClick={createDashboard}>
              {t('Save')}
            </button>
          </div>
        }
      >
        <div className="space-y-3 text-xs">
          <label className="block space-y-1.5">
            <span className="text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('NewDashboard')}
            </span>
            <input
              type="text"
              value={newDashName}
              onChange={(e) => setNewDashName(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === 'Enter') createDashboard();
              }}
              placeholder="Checkout SLA Overview"
              className="rl-input h-9 w-full"
              autoFocus
            />
          </label>
        </div>
      </SlideOverDrawer>

      {/* Widget Studio Right Slide-Over Drawer */}
      <SlideOverDrawer
        open={Boolean(modalWidget)}
        onClose={() => setModalWidget(null)}
        size="md"
        icon={<Plus className="h-4 w-4" />}
        title={t('AddWidget')}
        footer={
          <div className="flex justify-end gap-2">
            <button type="button" className="rl-btn h-8 px-3 text-xs" onClick={() => setModalWidget(null)}>
              {t('Cancel')}
            </button>
            <button type="button" className="rl-btn-primary h-8 px-4 text-xs" onClick={saveWidgetDraft}>
              {t('Save')}
            </button>
          </div>
        }
      >
        {modalWidget && (
          <div className="grid grid-cols-1 sm:grid-cols-2 gap-3.5 text-xs">
            <label className="sm:col-span-2 space-y-1">
              <span className="text-[11px] font-medium text-ink-muted">{t('WidgetTitle')}</span>
              <input
                type="text"
                value={modalWidget.title}
                onChange={(e) => setModalWidget({ ...modalWidget, title: e.target.value })}
                className="rl-input w-full"
              />
            </label>
            <div className="space-y-1">
              <span className="block text-[11px] font-medium text-ink-muted">{t('WidgetType')}</span>
              <SelectDropdown
                size="md"
                searchable
                value={modalWidget.type}
                onChange={(v) => setModalWidget({ ...modalWidget, type: v as WidgetType })}
                options={WIDGET_TYPE_OPTIONS}
                className="w-full"
                minMenuWidth={240}
              />
            </div>
            <div className="space-y-1">
              <span className="block text-[11px] font-medium text-ink-muted">{t('DataSource')}</span>
              <SelectDropdown
                size="md"
                searchable
                mono
                value={modalWidget.dataSource}
                onChange={(v) => setModalWidget({ ...modalWidget, dataSource: v as WidgetDataSource })}
                options={DATA_SOURCE_OPTIONS}
                className="w-full"
                minMenuWidth={240}
              />
            </div>
            <div className="space-y-1">
              <span className="block text-[11px] font-medium text-ink-muted">{t('WidthCols')}</span>
              <SelectDropdown
                size="md"
                searchable={false}
                value={String(modalWidget.w)}
                onChange={(v) => setModalWidget({ ...modalWidget, w: Number(v) })}
                options={[3, 4, 6, 8, 12].map((n) => ({ value: String(n), label: `${n} / 12` }))}
                className="w-full"
                minMenuWidth={140}
              />
            </div>
            <div className="space-y-1">
              <span className="block text-[11px] font-medium text-ink-muted">{t('HeightRows')}</span>
              <SelectDropdown
                size="md"
                searchable={false}
                value={String(modalWidget.h)}
                onChange={(v) => setModalWidget({ ...modalWidget, h: Number(v) })}
                options={[1, 2, 3].map((n) => ({ value: String(n), label: String(n) }))}
                className="w-full"
                minMenuWidth={120}
              />
            </div>
            <label className="space-y-1">
              <span className="text-[11px] font-medium text-ink-muted">{t('MetricNameLabel')}</span>
              <input
                type="text"
                value={modalWidget.metricName ?? ''}
                onChange={(e) => setModalWidget({ ...modalWidget, metricName: e.target.value })}
                className="rl-input w-full"
                placeholder="orders.created"
              />
            </label>
            <label className="space-y-1">
              <span className="text-[11px] font-medium text-ink-muted">{t('LimitLabel')}</span>
              <input
                type="number"
                min={1}
                max={100}
                value={modalWidget.limit ?? 12}
                onChange={(e) => setModalWidget({ ...modalWidget, limit: Number(e.target.value) })}
                className="rl-input w-full"
              />
            </label>
          </div>
        )}
      </SlideOverDrawer>
    </div>
  );
};
