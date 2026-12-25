import React, { useMemo } from 'react';
import { Cpu, Gauge, MemoryStick, Server, Timer, Waves } from 'lucide-react';
import type { MetricsResponse, RuntimeInstance, RuntimePoint, RuntimeResponse } from '../types';
import { useChartPalette } from '../components/EChart';
import { SelectDropdown } from '../components/SelectDropdown';
import { ChartPanel } from '../components/SeriesCharts';
import { type ChartSeries, TimeSeriesChart } from '../components/TimeSeriesChart';
import { EmptyState, KpiCard, Panel, QueryView } from '../components/UiPrimitives';
import { formatBytes, formatNumber, formatPercent, formatUptime, formatValue } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { globalFilterParams } from '../lib/timeRange';
import { useQuery } from '../lib/useQuery';
import { useRowHeight } from '../lib/viewport';
import type { ViewProps } from './viewProps';

const CHART_GROUP = 'runtime';
const MAX_SERIES = 8;

const getInstanceKey = (instance: RuntimeInstance): string => `${instance.latest.serviceName}|${instance.latest.instanceId}`;

export const MetricsRuntimeView: React.FC<ViewProps> = (props) => (
  <div className="space-y-6">
    <RuntimeSection {...props} />
    <CustomMetrics {...props} />
  </div>
);

const RuntimeSection: React.FC<ViewProps> = ({ filters, refreshKey, params, setParams, selectRange }) => {
  const { t } = usePrefs();
  const query = useQuery<RuntimeResponse>('/api/runtime', globalFilterParams(filters), refreshKey);
  return (
    <QueryView query={query}>
      {({ instances }) => {
        const instance = instances.find((i) => getInstanceKey(i) === params.process) ?? instances.find((i) => i.isHost) ?? instances[0];
        if (!instance) {
          return (
            <section className="rl-panel">
              <EmptyState icon={<Server className="h-5 w-5" />} title={t('NoRuntimeData')} subtitle={t('NoRuntimeDataHint')} />
            </section>
          );
        }
        const { latest } = instance;
        return (
          <div className="space-y-4 lg:space-y-5">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <SelectDropdown
                value={getInstanceKey(instance)}
                onChange={(process) => setParams({ process })}
                options={instances.map((i) => ({ value: getInstanceKey(i), label: i.latest.serviceName || i.latest.instanceId, description: i.latest.instanceId }))}
                icon={<Server className="h-3.5 w-3.5" />}
                ariaLabel={t('LabelInstance')}
                minMenuWidth={280}
                className="max-w-full min-w-56"
              />
              <span className="text-2xs text-ink-muted">{[latest.frameworkDescription, latest.osDescription].filter(Boolean).join(' · ')}</span>
            </div>
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:gap-4 xl:grid-cols-5">
              <KpiCard icon={<Cpu className="h-4 w-4" />} label={t('CpuUsage')} value={formatPercent(latest.cpuUsagePercent)} sub={latest.processorCount > 0 ? t('LogicalCoreCount', { count: formatNumber(latest.processorCount) }) : undefined} tone={latest.cpuUsagePercent >= 85 ? 'warn' : 'default'} />
              <KpiCard icon={<MemoryStick className="h-4 w-4" />} label={t('WorkingSet')} value={formatBytes(latest.workingSetBytes)} sub={`${t('GcHeap')} ${formatBytes(latest.managedHeapBytes)}`} />
              <KpiCard icon={<Waves className="h-4 w-4" />} label={t('AllocationRate')} value={`${formatBytes(latest.allocationRateBytesPerSec)}/s`} sub={`${t('GcPause')} ${formatPercent(latest.gcPauseTimePercentage)}`} tone={latest.gcPauseTimePercentage >= 10 ? 'warn' : 'default'} />
              <KpiCard icon={<Gauge className="h-4 w-4" />} label={t('Threads')} value={formatNumber(latest.threadPoolWorkerThreads)} sub={`${t('ThreadQueue')} ${formatNumber(latest.threadPoolQueueLength)}`} tone={latest.threadPoolQueueLength > 100 ? 'warn' : 'default'} />
              <KpiCard icon={<Timer className="h-4 w-4" />} label={t('Uptime')} value={formatUptime(latest.uptimeSeconds)} />
            </div>
            <RuntimeCharts history={instance.history} isStale={query.isStale} selectRange={selectRange} />
          </div>
        );
      }}
    </QueryView>
  );
};

const RuntimeCharts: React.FC<{ history: RuntimePoint[]; isStale: boolean; selectRange: ViewProps['selectRange'] }> = ({ history, isStale, selectRange }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();

  const charts = useMemo(() => {
    const times = history.map((p) => new Date(p.timestampUtc).getTime());
    const pick = (key: Exclude<keyof RuntimePoint, 'timestampUtc'>): Array<[number, number]> => history.map((p, i) => [times[i], p[key]]);
    // Collections are counted since the process started; a restart begins at zero again.
    const increase = (key: 'gen0Collections' | 'gen1Collections' | 'gen2Collections'): Array<[number, number]> => history.slice(1).map((p, i) => [times[i + 1], Math.max(0, p[key] - history[i][key])]);
    const latest = history.at(-1);
    const [c1, c2, c3] = palette.series;
    const percent = (key: 'cpuUsagePercent' | 'gcPauseTimePercentage') => {
      const peak = Math.max(...history.map((p) => p[key]));
      return (v: number) => formatPercent(v, peak < 1 ? 2 : peak < 10 ? 1 : 0);
    };
    const list: Array<{ title: string; format: (v: number) => string; max?: number; isBytes?: boolean; series: ChartSeries[] }> = [
      { title: t('CpuUsage'), format: percent('cpuUsagePercent'), max: Math.max(...history.map((p) => p.cpuUsagePercent)) > 50 ? 100 : undefined, series: [{ name: t('CpuUsage'), color: c1, area: true, data: pick('cpuUsagePercent') }] },
      { title: t('MemoryHistory'), format: formatBytes, isBytes: true, series: [{ name: t('WorkingSet'), color: c1, summary: formatBytes(latest?.workingSetBytes ?? 0), data: pick('workingSetBytes') }, { name: t('GcHeap'), color: c2, summary: formatBytes(latest?.managedHeapBytes ?? 0), data: pick('managedHeapBytes') }] },
      { title: t('AllocationRate'), format: (v) => `${formatBytes(v)}/s`, isBytes: true, series: [{ name: t('AllocationRate'), color: c1, area: true, data: pick('allocationRateBytesPerSec') }] },
      { title: t('GcPause'), format: percent('gcPauseTimePercentage'), series: [{ name: t('GcPause'), color: c1, area: true, data: pick('gcPauseTimePercentage') }] },
      {
        title: t('GcCollections'),
        format: (v) => formatNumber(v),
        series: [
          { name: 'Gen 0', color: c1, type: 'bar', stack: 'gc', data: increase('gen0Collections') },
          { name: 'Gen 1', color: c2, type: 'bar', stack: 'gc', data: increase('gen1Collections') },
          { name: 'Gen 2', color: c3, type: 'bar', stack: 'gc', data: increase('gen2Collections') },
        ],
      },
      { title: t('ThreadPool'), format: (v) => formatNumber(v), series: [{ name: t('Threads'), color: c1, summary: formatNumber(latest?.threadPoolWorkerThreads ?? 0), data: pick('threadPoolWorkerThreads') }, { name: t('ThreadQueue'), color: c2, summary: formatNumber(latest?.threadPoolQueueLength ?? 0), data: pick('threadPoolQueueLength') }] },
    ];
    return list;
  }, [history, palette, t]);

  if (history.length < 2) {
    return (
      <section className="rl-panel">
        <EmptyState icon={<Gauge className="h-5 w-5" />} title={t('NoData')} />
      </section>
    );
  }
  return (
    <div className="grid grid-cols-1 gap-4 md:grid-cols-2 lg:gap-5 2xl:grid-cols-3">
      {charts.map((chart) => (
        <ChartPanel key={chart.title} title={chart.title} isEmpty={false} isStale={isStale} height={212}>
          {(height) => <TimeSeriesChart height={height} group={CHART_GROUP} label={chart.title} format={chart.format} max={chart.max} isBytes={chart.isBytes} series={chart.series} onSelectRange={selectRange} />}
        </ChartPanel>
      ))}
    </div>
  );
};

const CustomMetrics: React.FC<ViewProps> = ({ filters, refreshKey, params, setParams, selectRange }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const chartHeight = useRowHeight(300);
  const query = useQuery<MetricsResponse>('/api/metrics', { ...globalFilterParams(filters), name: params.metric }, refreshKey);

  return (
    <QueryView query={query}>
      {(data) => {
        if (data.names.length === 0) {
          return (
            <Panel title={t('Metrics')}>
              <EmptyState icon={<Gauge className="h-5 w-5" />} title={t('NoMetricsRecorded')} subtitle={t('NoMetricsRecordedHint')} />
            </Panel>
          );
        }
        const shown = data.series.slice(0, MAX_SERIES);
        const series = shown.map((s, index) => ({ name: s.label, color: palette.series[index], data: s.points.map((p): [number, number] => [new Date(p.timestampUtc).getTime(), p.value]) }));
        return (
          <Panel
            title={t('Metrics')}
            subtitle={t('MetricsHint')}
            isStale={query.isStale}
            actions={
              <SelectDropdown
                searchable={data.names.length > 8}
                mono
                align="end"
                value={data.selected}
                onChange={(metric) => setParams({ metric })}
                options={data.names.map((name) => ({ value: name, label: name }))}
                ariaLabel={t('Metrics')}
                minMenuWidth={320}
                className="max-w-full sm:max-w-md"
              />
            }
            bodyClassName="p-4"
          >
            {series.length === 0 ? (
              <div className="py-16 text-center text-xs text-ink-muted">{t('NoData')}</div>
            ) : (
              <>
                <TimeSeriesChart height={chartHeight} label={data.selected} format={(v) => formatValue(v, data.unit)} series={series} onSelectRange={selectRange} />
                <div className="mt-4 overflow-x-auto rounded-lg border border-borderc-subtle">
                  <table className="rl-table">
                    <thead>
                      <tr>
                        <th>{t('Series')}</th>
                        <th className="text-end">{t('LatestValue')}</th>
                        <th className="text-end">{t('MinShort')}</th>
                        <th className="text-end">{t('MaxShort')}</th>
                      </tr>
                    </thead>
                    <tbody>
                      {shown.map((s, index) => {
                        const values = s.points.map((p) => p.value);
                        return (
                          <tr key={s.label}>
                            <td className="min-w-52">
                              <span className="flex items-center gap-2 font-mono text-2xs">
                                <span className="h-2 w-2 shrink-0 rounded-[2px]" style={{ backgroundColor: palette.series[index] }} aria-hidden />
                                {s.label}
                              </span>
                            </td>
                            {[s.latest, Math.min(...values), Math.max(...values)].map((value, i) => (
                              <td key={i} className={`text-end whitespace-nowrap tabular-nums ${i === 0 ? 'font-semibold' : 'text-ink-secondary'}`}>
                                {formatValue(value, data.unit)}
                              </td>
                            ))}
                          </tr>
                        );
                      })}
                    </tbody>
                  </table>
                </div>
                {data.series.length > MAX_SERIES && <p className="mt-2 text-2xs text-ink-muted">{t('SeriesTruncated', { shown: MAX_SERIES, total: data.series.length })}</p>}
              </>
            )}
          </Panel>
        );
      }}
    </QueryView>
  );
};
