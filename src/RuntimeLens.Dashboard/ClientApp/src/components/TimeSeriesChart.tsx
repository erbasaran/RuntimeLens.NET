import React, { useMemo, useRef, useState } from 'react';
import { Download, Maximize2, X } from 'lucide-react';
import { downloadCsv } from '../lib/csv';
import { formatAxisTime, formatInterval, formatTimestamp } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { useViewport } from '../lib/viewport';
import { type ChartPalette, EChart, getAxisStyle, getTooltipStyle, tooltipHtml, useChartPalette } from './EChart';
import { useDialog } from './UiPrimitives';

type Point = [number, number | null];

export interface ChartSeries {
  name: string;
  color: string;
  data: Point[];
  type?: 'line' | 'bar';
  stack?: string;
  area?: boolean;
  /** Key figure of the whole range, shown next to the name. */
  summary?: string;
}

interface TimeSeriesChartProps {
  series: ChartSeries[];
  format: (value: number) => string;
  stepSeconds?: number;
  /** Every value stands for an interval of this length instead of a moment. */
  isBucketed?: boolean;
  /** Height including the legend. */
  height?: number;
  group?: string;
  label?: string;
  max?: number;
  isBytes?: boolean;
  threshold?: { value: number; label: string };
  onSelectRange?: (from: number, to: number) => void;
}

const LEGEND_HEIGHT = 30;
const MAX_TABLE_ROWS = 500;
/** Rounded corners cost time and are not visible anymore when the points are this close. */
const MAX_SMOOTH_POINTS = 400;

/** Leaves a gap where nothing was recorded for a while, for example because the application was stopped. */
function splitGaps(data: Point[]): Point[] {
  if (data.length < 4) return data;
  const steps = data.slice(1).map(([time], i) => time - data[i][0]);
  const usual = [...steps].sort((a, b) => a - b)[Math.floor(steps.length / 2)];
  if (usual <= 0 || !steps.some((step) => step > usual * 3.5)) return data;
  return data.flatMap((point, i): Point[] => (i > 0 && steps[i - 1] > usual * 3.5 ? [[data[i - 1][0] + usual, null], point] : [point]));
}

const isAlone = (data: Point[], i: number): boolean => data[i][1] !== null && (data[i - 1]?.[1] ?? null) === null && (data[i + 1]?.[1] ?? null) === null;

/** Axis steps for sizes: 64 MB, 128 MB instead of 47.7 MB, 95.4 MB. */
function getByteScale(peak: number): { max: number; interval: number } | undefined {
  if (peak <= 0) return undefined;
  const unit = 1024 ** Math.floor(Math.log(peak) / Math.log(1024));
  const interval = [1, 2, 4, 8, 16, 32, 64, 128, 256, 512].find((step) => peak / unit / step <= 4.5) ?? 512;
  return { interval: interval * unit, max: Math.ceil(peak / unit / interval) * interval * unit };
}

function getPeak(series: ChartSeries[]): number {
  const sums = new Map<string, number>();
  let peak = 0;
  for (const { data, stack } of series) {
    for (const [time, value] of data) {
      const key = `${stack}|${time}`;
      const total = (value ?? 0) + (stack ? (sums.get(key) ?? 0) : 0);
      if (stack) sums.set(key, total);
      if (total > peak) peak = total;
    }
  }
  return peak;
}

const withAlpha = (color: string, alpha: number): string => `${color}${Math.round(alpha * 255).toString(16).padStart(2, '0')}`;

const getFill = (color: string, palette: ChartPalette) => ({
  type: 'linear',
  x: 0,
  y: 0,
  x2: 0,
  y2: 1,
  colorStops: [
    { offset: 0, color: withAlpha(color, palette.isDark ? 0.3 : 0.22) },
    { offset: 1, color: withAlpha(color, 0.02) },
  ],
});

function createLines(s: ChartSeries, palette: ChartPalette, markLine: unknown): object[] {
  const data = splitGaps(s.data);
  const alone = data.filter((_, i) => isAlone(data, i));
  const dot = { color: s.color, borderColor: palette.surface, borderWidth: 2 };
  const line = {
    name: s.name,
    type: 'line',
    data,
    color: s.color,
    // Dots only appear at the crosshair.
    symbol: 'circle',
    showSymbol: false,
    symbolSize: 9 * palette.scale,
    connectNulls: false,
    sampling: data.length > 600 ? 'lttb' : undefined,
    smooth: data.length <= MAX_SMOOTH_POINTS ? 0.3 : false,
    smoothMonotone: 'x',
    lineStyle: { width: 2 * palette.scale, cap: 'round', join: 'round' },
    itemStyle: dot,
    areaStyle: s.area ? { color: getFill(s.color, palette) } : undefined,
    emphasis: { scale: false, lineStyle: { width: 2 * palette.scale }, itemStyle: dot },
    markLine,
  };
  // A value without neighbors has no line, so it always gets a dot.
  return alone.length === 0 ? [line] : [line, { name: s.name, type: 'line', data: alone, color: s.color, symbol: 'circle', showAllSymbol: true, symbolSize: 7 * palette.scale, lineStyle: { opacity: 0 }, silent: true, emphasis: { disabled: true } }];
}

function createBars(s: ChartSeries, above: ChartSeries[], palette: ChartPalette, runningSince: number, markLine: unknown): object[] {
  return [
    {
      name: s.name,
      type: 'bar',
      stack: s.stack,
      color: s.color,
      barMaxWidth: 26 * palette.scale,
      barCategoryGap: '26%',
      data: s.data.map((point, i) => ({
        value: point,
        itemStyle: {
          // Only the end of the whole bar is round, whichever part that is.
          borderRadius: s.stack && above.some((other) => (other.data[i]?.[1] ?? 0) > 0) ? 0 : [3, 3, 0, 0],
          opacity: point[0] >= runningSince ? 0.45 : 1,
        },
      })),
      emphasis: { disabled: true },
      markLine,
    },
  ];
}

/** Values over time with one shared axis, a legend for more than one series, and a crosshair that lists all values. */
export const TimeSeriesChart: React.FC<TimeSeriesChartProps> = (props) => {
  const { t } = usePrefs();
  const [isEnlarged, setIsEnlarged] = useState(false);
  return (
    <div className="group/chart relative">
      <Plot {...props} />
      <button
        type="button"
        onClick={() => setIsEnlarged(true)}
        title={t('ExpandChart')}
        aria-label={`${t('ExpandChart')}: ${props.label ?? ''}`}
        className="absolute end-0 top-0 inline-flex h-7 w-7 items-center justify-center rounded-md bg-surface-1/85 text-ink-muted opacity-0 transition-opacity group-hover/chart:opacity-100 hover:bg-surface-2 hover:text-ink-primary focus-visible:opacity-100 [@media(hover:none)]:opacity-100"
      >
        <Maximize2 className="h-3.5 w-3.5" />
      </button>
      {isEnlarged && <ChartDialog {...props} onClose={() => setIsEnlarged(false)} />}
    </div>
  );
};

const Plot: React.FC<TimeSeriesChartProps> = ({ series, format, stepSeconds = 10, isBucketed = false, height = 220, group, label, max, isBytes, threshold, onSelectRange }) => {
  const palette = useChartPalette();
  const { t, lang } = usePrefs();
  const formatRef = useRef(format);
  formatRef.current = format;
  const [hidden, setHidden] = useState<string[]>([]);
  const shown = useMemo(() => {
    const visible = series.filter((s) => !hidden.includes(s.name));
    return visible.length > 0 ? visible : series;
  }, [series, hidden]);
  const toggle = (name: string) => {
    const next = hidden.includes(name) ? hidden.filter((n) => n !== name) : [...hidden, name];
    setHidden(series.every((s) => next.includes(s.name)) ? [] : next);
  };

  const option = useMemo(() => {
    const times = shown.flatMap((s) => (s.data.length > 0 ? [s.data[0][0], s.data[s.data.length - 1][0]] : []));
    const span = times.length > 0 ? Math.max(...times) - Math.min(...times) : 0;
    const axis = getAxisStyle(palette);
    const peak = getPeak(shown);
    const byteScale = isBytes ? getByteScale(peak) : undefined;
    const isBar = shown.some((s) => s.type === 'bar');
    // The current interval has not ended, so its count is still growing and must not look like a drop.
    const runningSince = isBucketed ? Date.now() - stepSeconds * 1000 : Infinity;
    // A threshold far above the values would flatten them to a line.
    const markLine =
      threshold && threshold.value <= peak * 1.5
        ? {
            silent: true,
            symbol: 'none',
            animation: false,
            lineStyle: { color: palette.warn, type: 'dashed', width: 1 },
            label: { formatter: threshold.label, color: palette.muted, fontSize: 11 * palette.scale, fontFamily: palette.fontFamily, position: 'insideStartTop', backgroundColor: withAlpha(palette.surface, 0.82), borderRadius: 3, padding: [2, 4] },
            data: [{ yAxis: threshold.value }],
          }
        : undefined;
    return {
      textStyle: { fontFamily: palette.fontFamily },
      grid: { top: 10, right: 10, bottom: 4, left: 4, outerBoundsMode: 'same', outerBoundsContain: 'axisLabel' },
      tooltip: {
        ...getTooltipStyle(palette),
        trigger: 'axis',
        axisPointer: { type: isBar ? 'shadow' : 'line', lineStyle: { color: palette.muted, width: 1, type: 'solid', opacity: 0.6 }, shadowStyle: { color: palette.gridLine } },
        formatter: (input: unknown) => {
          const items = (Array.isArray(input) ? input : [input]) as Array<{ seriesName: string; value: Point; color: string }>;
          if (items.length === 0) return '';
          const time = items[0].value[0];
          const values = items.filter((item, i) => items.findIndex((other) => other.seriesName === item.seriesName) === i);
          const rows = values.map((item) => ({ label: item.seriesName, value: item.value[1] === null ? '—' : formatRef.current(item.value[1]), color: item.color }));
          const total = shown.length > 1 && shown.every((s) => s.stack) ? { label: t('Total'), value: formatRef.current(values.reduce((sum, item) => sum + (item.value[1] ?? 0), 0)) } : undefined;
          return tooltipHtml(isBucketed ? formatInterval(time, stepSeconds) : formatTimestamp(time, false), rows, { total, note: time >= runningSince ? t('IntervalRunning') : undefined });
        },
      },
      brush: onSelectRange
        ? { xAxisIndex: 0, brushStyle: { color: palette.gridLine, borderColor: palette.series[0], borderWidth: 1 }, throttleType: 'debounce', throttleDelay: 100, outOfBrush: { colorAlpha: 1 } }
        : undefined,
      toolbox: { show: false },
      xAxis: {
        ...axis,
        type: 'time',
        splitLine: { show: false },
        axisLabel: { ...axis.axisLabel, formatter: (value: number) => formatAxisTime(value, stepSeconds, span) },
      },
      yAxis: {
        ...axis,
        type: 'value',
        min: 0,
        max: byteScale?.max ?? max,
        interval: byteScale?.interval,
        splitNumber: 4,
        axisLine: { show: false },
        axisLabel: { ...axis.axisLabel, formatter: (value: number) => formatRef.current(value) },
      },
      series: shown.flatMap((s, index) => {
        const line = index === 0 ? markLine : undefined;
        return s.type === 'bar' ? createBars(s, shown.slice(index + 1), palette, runningSince, line) : createLines(s, palette, line);
      }),
    };
    // The language changes how numbers are formatted.
  }, [shown, palette, stepSeconds, isBucketed, max, isBytes, threshold?.value, threshold?.label, Boolean(onSelectRange), lang, t]);

  const hasLegend = series.length > 1;
  return (
    <>
      {hasLegend && (
        <ul className="-ms-1.5 flex flex-wrap items-center gap-x-1 pe-8" style={{ minHeight: LEGEND_HEIGHT * palette.scale }}>
          {series.map((s) => (
            <li key={s.name} className="min-w-0">
              <button
                type="button"
                aria-pressed={shown.includes(s)}
                onClick={() => toggle(s.name)}
                title={`${t('ToggleSeries')}: ${s.name}`}
                className={`flex max-w-64 items-center gap-1.5 rounded-md px-1.5 py-1 text-2xs transition-colors hover:bg-surface-2 ${shown.includes(s) ? '' : 'opacity-45'}`}
              >
                <span className={`shrink-0 ${s.type === 'bar' ? 'h-2 w-2 rounded-[2px]' : 'h-[3px] w-3 rounded-full'}`} style={{ backgroundColor: s.color }} aria-hidden />
                <span className={`truncate text-ink-secondary ${shown.includes(s) ? '' : 'line-through'}`}>{s.name}</span>
                {s.summary && <span className="font-semibold whitespace-nowrap text-ink-primary tabular-nums">{s.summary}</span>}
              </button>
            </li>
          ))}
        </ul>
      )}
      <EChart option={option} height={height - (hasLegend ? LEGEND_HEIGHT * palette.scale : 0)} group={group} label={label} onSelectRange={onSelectRange} />
    </>
  );
};

/** The chart with room for details, and its values as a table. */
const ChartDialog: React.FC<TimeSeriesChartProps & { onClose: () => void }> = ({ onClose, ...chart }) => {
  const { t } = usePrefs();
  const dialog = useDialog(true, onClose);
  const viewport = useViewport();
  const { series, format, label = '', isBucketed, stepSeconds = 10 } = chart;

  const rows = useMemo(() => {
    const values = series.map((s) => new Map(s.data));
    const times = [...new Set(series.flatMap((s) => s.data.map(([time]) => time)))].sort((a, b) => b - a);
    return times.map((time) => ({ time, values: values.map((map) => map.get(time) ?? null) }));
  }, [series]);

  const save = () =>
    downloadCsv(label, [
      ['timestamp_utc', ...series.map((s) => s.name)],
      ...[...rows].reverse().map((row) => [new Date(row.time).toISOString(), ...row.values.map((value) => (value === null ? '' : String(value)))]),
    ]);

  return (
    <div className="fixed inset-0 z-[75] flex items-center justify-center p-3 sm:p-6 2xl:p-10">
      <div className="fixed inset-0 bg-black/60" onClick={onClose} />
      <div {...dialog} aria-label={label} className="rl-popover-in relative z-10 flex h-full w-full flex-col overflow-hidden rounded-2xl border border-borderc-strong bg-surface-1 shadow-elevated focus:outline-none">
        <header className="flex shrink-0 items-start justify-between gap-3 px-5 pt-4 pb-2">
          <div className="min-w-0">
            <h3 className="truncate text-sm font-semibold text-ink-primary">{label}</h3>
            {chart.onSelectRange && <p className="mt-0.5 text-2xs text-ink-muted">{t('ChartZoomHint')}</p>}
          </div>
          <div className="flex shrink-0 items-center gap-2">
            <button type="button" className="rl-btn" onClick={save}>
              <Download className="h-3.5 w-3.5" />
              <span className="max-sm:sr-only">{t('ExportCsv')}</span>
            </button>
            <button type="button" onClick={onClose} className="rounded-lg p-1.5 text-ink-muted transition-colors hover:bg-surface-2 hover:text-ink-primary" aria-label={t('Close')} title={t('Close')}>
              <X className="h-4 w-4" />
            </button>
          </div>
        </header>
        <div className="shrink-0 px-5 pb-3">
          <Plot {...chart} group={undefined} height={Math.max(220, Math.round(viewport.height * 0.52))} />
        </div>
        <div className="min-h-0 flex-1 overflow-auto border-t border-borderc-subtle">
          <table className="rl-table">
            <thead className="sticky top-0 z-10 bg-surface-1">
              <tr>
                <th>{t('ColDate')}</th>
                {series.map((s) => (
                  <th key={s.name} className="text-end">
                    {s.name}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {rows.slice(0, MAX_TABLE_ROWS).map((row) => (
                <tr key={row.time}>
                  <td className="whitespace-nowrap text-ink-secondary tabular-nums">{isBucketed ? formatInterval(row.time, stepSeconds) : formatTimestamp(row.time, false)}</td>
                  {row.values.map((value, i) => (
                    <td key={series[i].name} className="text-end whitespace-nowrap tabular-nums">
                      {value === null ? <span className="text-ink-muted">—</span> : format(value)}
                    </td>
                  ))}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>
    </div>
  );
};
