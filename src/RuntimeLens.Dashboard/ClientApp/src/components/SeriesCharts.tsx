import React, { useMemo } from 'react';
import type { TimeSeries } from '../types';
import { formatDuration, formatNumber, formatPercent } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { useRowHeight, useViewport, WIDE } from '../lib/viewport';
import { useChartPalette } from './EChart';
import { TimeSeriesChart } from './TimeSeriesChart';
import { Panel } from './UiPrimitives';

const CHART_HEIGHT = 236;

interface SeriesChartProps {
  series: TimeSeries;
  height?: number;
  group?: string;
  label?: string;
  onSelectRange?: (from: number, to: number) => void;
}

const getTimes = (series: TimeSeries): number[] => series.points.map((p) => new Date(p.timestampUtc).getTime());

/** Successful and failed calls per interval. */
export const ThroughputChart: React.FC<SeriesChartProps> = ({ series, ...rest }) => {
  const { t, lang } = usePrefs();
  const palette = useChartPalette();
  const data = useMemo(() => {
    const times = getTimes(series);
    const failed = series.points.reduce((sum, p) => sum + p.errorCount, 0);
    const total = series.points.reduce((sum, p) => sum + p.count, 0);
    return [
      { name: t('Successful'), color: palette.series[0], type: 'bar' as const, stack: 'calls', summary: formatNumber(total - failed), data: series.points.map((p, i): [number, number] => [times[i], p.count - p.errorCount]) },
      { name: t('Failed'), color: palette.crit, type: 'bar' as const, stack: 'calls', summary: formatNumber(failed), data: series.points.map((p, i): [number, number] => [times[i], p.errorCount]) },
    ];
  }, [series, palette, t, lang]);
  return <TimeSeriesChart isBucketed series={data} stepSeconds={series.stepSeconds} format={(value) => formatNumber(value)} label={t('RequestsOverTime')} {...rest} />;
};

export interface LatencySummary {
  p50LatencyMs?: number;
  p95LatencyMs?: number;
  p99LatencyMs?: number;
}

/** Latency percentiles per interval. Intervals without calls have no latency and stay empty. */
export const LatencyChart: React.FC<SeriesChartProps & { thresholdMs?: number; summary?: LatencySummary }> = ({ series, thresholdMs, summary, ...rest }) => {
  const { t, lang } = usePrefs();
  const palette = useChartPalette();
  const { p50LatencyMs, p95LatencyMs, p99LatencyMs } = summary ?? {};
  const data = useMemo(() => {
    const times = getTimes(series);
    const pick = (key: 'p50Ms' | 'p95Ms' | 'p99Ms') => series.points.map((p, i): [number, number | null] => [times[i], p.count > 0 ? p[key] : null]);
    const describe = (value: number | undefined) => (value === undefined ? undefined : formatDuration(value));
    return [
      { name: 'P50', color: palette.series[0], summary: describe(p50LatencyMs), data: pick('p50Ms') },
      { name: 'P95', color: palette.series[1], summary: describe(p95LatencyMs), data: pick('p95Ms') },
      { name: 'P99', color: palette.series[6], summary: describe(p99LatencyMs), data: pick('p99Ms') },
    ];
  }, [series, palette, p50LatencyMs, p95LatencyMs, p99LatencyMs, lang]);
  return (
    <TimeSeriesChart
      isBucketed
      series={data}
      stepSeconds={series.stepSeconds}
      format={formatDuration}
      label={t('LatencyOverTime')}
      threshold={thresholdMs ? { value: thresholdMs, label: `${t('SlowThreshold')} ${formatDuration(thresholdMs)}` } : undefined}
      {...rest}
    />
  );
};

/** Share of failed calls per interval. A few errors are hardly visible in the number of calls, but they are here. */
export const ErrorRateChart: React.FC<SeriesChartProps> = ({ series, ...rest }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const { data, digits } = useMemo(() => {
    const times = getTimes(series);
    const values = series.points.map((p, i): [number, number | null] => [times[i], p.count > 0 ? (p.errorCount / p.count) * 100 : null]);
    const peak = Math.max(0, ...values.map(([, value]) => value ?? 0));
    return { data: [{ name: t('ErrorRate'), color: palette.crit, area: true, data: values }], digits: peak > 0 && peak < 2 ? 2 : 1 };
  }, [series, palette, t]);
  return <TimeSeriesChart isBucketed series={data} stepSeconds={series.stepSeconds} format={(value) => formatPercent(value, digits)} label={t('Source_ErrorRateSeries')} {...rest} />;
};

export const hasCalls = (series: TimeSeries | undefined): boolean => Boolean(series?.points.some((p) => p.count > 0));

/** More room is worth more intervals. */
export const useSeriesPoints = (): string => (useViewport().width >= WIDE ? '120' : '60');

/** Panel with a chart, or with the reason why there is none, in the same height. */
export const ChartPanel: React.FC<{ title: string; subtitle?: string; isEmpty: boolean; isStale?: boolean; height?: number; children: (height: number) => React.ReactNode; actions?: React.ReactNode }> = ({
  title,
  subtitle,
  isEmpty,
  isStale,
  height = CHART_HEIGHT,
  children,
  actions,
}) => {
  const { t } = usePrefs();
  const rowHeight = useRowHeight(height);
  return (
    <Panel isPlain title={title} subtitle={subtitle} actions={actions} isStale={isStale} bodyClassName="px-4 pt-1 pb-3">
      {isEmpty ? (
        <div className="flex items-center justify-center text-center text-xs text-ink-muted" style={{ height: rowHeight }}>
          {t('NoData')}
        </div>
      ) : (
        children(rowHeight)
      )}
    </Panel>
  );
};

/** The three questions about every kind of call: how many, how fast, how many failed. The last one appears as soon as there is room for it. */
export const SeriesPanels: React.FC<{
  series: TimeSeries;
  group: string;
  title: string;
  subtitle?: string;
  isStale?: boolean;
  thresholdMs?: number;
  summary?: LatencySummary;
  onSelectRange: (from: number, to: number) => void;
}> = ({ series, group, title, subtitle, isStale, thresholdMs, summary, onSelectRange }) => {
  const { t } = usePrefs();
  const { width } = useViewport();
  const isEmpty = !hasCalls(series);
  const shared = { series, group, onSelectRange };
  return (
    <div className="grid grid-cols-1 gap-4 lg:gap-5 xl:grid-cols-2 3xl:grid-cols-3">
      <ChartPanel title={title} subtitle={subtitle} isEmpty={isEmpty} isStale={isStale}>
        {(height) => <ThroughputChart {...shared} label={title} height={height} />}
      </ChartPanel>
      <ChartPanel title={t('LatencyOverTime')} subtitle={subtitle} isEmpty={isEmpty} isStale={isStale}>
        {(height) => <LatencyChart {...shared} height={height} thresholdMs={thresholdMs} summary={summary} />}
      </ChartPanel>
      {width >= WIDE && (
        <ChartPanel title={t('Source_ErrorRateSeries')} subtitle={subtitle} isEmpty={isEmpty} isStale={isStale}>
          {(height) => <ErrorRateChart {...shared} height={height} />}
        </ChartPanel>
      )}
    </div>
  );
};
