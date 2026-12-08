import React, { useMemo, useState } from 'react';
import {
  Activity,
  AlertOctagon,
  AlertTriangle,
  Bell,
  Clock,
  Cpu,
  Gauge,
  Zap,
} from 'lucide-react';
import type { NavViewId, OverviewResponse } from '../types';
import {
  formatBytes,
  formatCompact,
  formatDuration,
  formatShortTime,
  formatUptime,
} from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { EChart, useChartPalette } from '../components/EChart';
import { Badge, EmptyState, ErrorState, KpiCard, LoadingState, severityTone } from '../components/UiPrimitives';

interface OverviewViewProps {
  data: OverviewResponse | null;
  loading?: boolean;
  error?: string | null;
  onRetry?: () => void;
  onInspectTrace: (traceId: string) => void;
  onNavigate: (view: NavViewId, filterEndpoint?: string) => void;
}

export const OverviewView: React.FC<OverviewViewProps> = ({
  data,
  loading = false,
  error = null,
  onRetry,
  onInspectTrace,
  onNavigate,
}) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const [opsMode, setOpsMode] = useState<'slow' | 'busiest'>('slow');

  const timelineOption = useMemo(() => {
    const items = data?.recentTimeline ?? [];
    const slowThreshold = data?.slowThresholdMs ?? 500;
    return {
      tooltip: {
        trigger: 'axis',
        axisPointer: { type: 'shadow' },
        backgroundColor: palette.tooltipBg,
        borderColor: palette.tooltipBorder,
        textStyle: { color: palette.tooltipText, fontSize: 12 },
        formatter: (params: unknown) => {
          const arr = Array.isArray(params) ? params : [params];
          const first = arr[0] as { dataIndex?: number } | undefined;
          const idx = first?.dataIndex ?? -1;
          const item = items[idx];
          if (!item) return '';
          return `
            <div style="font-family:monospace;font-size:11px;line-height:1.5">
              <div style="font-weight:700;margin-bottom:4px">${item.operationName}</div>
              <div>${t('ColCategory')}: <b>${item.category}</b></div>
              <div>${t('ColDuration')}: <b>${formatDuration(item.durationMs)}</b></div>
              <div>${t('ColMemory')}: <b>${formatBytes(item.memoryAllocatedBytes)}</b></div>
              <div style="opacity:.7">${formatShortTime(item.startTimestampUtc)}</div>
            </div>
          `;
        },
      },
      grid: { top: 28, right: 16, bottom: 26, left: 48 },
      xAxis: {
        type: 'category',
        data: items.map((i) => formatShortTime(i.startTimestampUtc)),
        axisLabel: { color: palette.muted, fontSize: 10 },
        axisLine: { lineStyle: { color: palette.axisLine } },
        axisTick: { show: false },
      },
      yAxis: {
        type: 'value',
        min: 0,
        name: 'ms',
        nameTextStyle: { color: palette.muted, fontSize: 10 },
        axisLabel: { color: palette.muted, fontSize: 10 },
        splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
      },
      series: [
        {
          name: t('ColDuration'),
          type: 'bar',
          barMaxWidth: 18,
          data: items.map((i) => ({
            value: i.durationMs,
            traceId: i.traceId,
            itemStyle: {
              borderRadius: [5, 5, 0, 0],
              color: i.hasError
                ? palette.rose
                : i.isSlow
                  ? palette.amber
                  : palette.blue,
            },
          })),
          markLine: {
            silent: true,
            symbol: 'none',
            lineStyle: { color: palette.amber, type: 'dashed', width: 1.2 },
            label: {
              formatter: `${t('SlowThreshold')}: ${slowThreshold}ms`,
              color: palette.amber,
              backgroundColor: palette.tooltipBg,
              borderColor: palette.amber,
              borderWidth: 1,
              borderRadius: 4,
              padding: [2, 6],
              fontSize: 10,
              position: 'insideEndTop',
            },
            data: [{ yAxis: slowThreshold }],
          },
        },
        {
          name: 'Trend',
          type: 'line',
          smooth: 0.25,
          smoothMonotone: 'x',
          symbol: 'none',
          lineStyle: { width: 2, color: palette.cyan },
          areaStyle: {
            color: {
              type: 'linear',
              x: 0,
              y: 0,
              x2: 0,
              y2: 1,
              colorStops: [
                { offset: 0, color: 'rgba(6, 182, 212, 0.22)' },
                { offset: 1, color: 'rgba(6, 182, 212, 0.01)' },
              ],
            },
          },
          data: items.map((i) => i.durationMs),
        },
      ],
    };
  }, [data, palette, t]);

  const categoryOption = useMemo(() => {
    const cats = data?.categoryBreakdown ?? [];
    const total = cats.reduce((s, c) => s + c.count, 0);
    return {
      tooltip: {
        trigger: 'item',
        backgroundColor: palette.tooltipBg,
        borderColor: palette.tooltipBorder,
        textStyle: { color: palette.tooltipText, fontSize: 12 },
      },
      legend: {
        bottom: 0,
        icon: 'circle',
        itemWidth: 8,
        itemHeight: 8,
        textStyle: { color: palette.muted, fontSize: 11 },
      },
      title: {
        text: formatCompact(total),
        subtext: t('Spans'),
        left: 'center',
        top: '35%',
        itemGap: 2,
        textStyle: { color: palette.text, fontSize: 22, fontWeight: 700 },
        subtextStyle: { color: palette.muted, fontSize: 11 },
      },
      series: [
        {
          type: 'pie',
          radius: ['58%', '78%'],
          center: ['50%', '43%'],
          padAngle: 3,
          itemStyle: { borderRadius: 6 },
          label: { show: false },
          color: palette.series,
          data: cats.map((c) => ({ name: c.category || 'General', value: c.count })),
        },
      ],
    };
  }, [data, palette, t]);

  const opsOption = useMemo(() => {
    const rows = opsMode === 'slow' ? data?.topSlowOperations ?? [] : data?.topBusiestOperations ?? [];
    const reversed = [...rows].reverse();
    return {
      tooltip: {
        trigger: 'axis',
        axisPointer: { type: 'shadow' },
        backgroundColor: palette.tooltipBg,
        borderColor: palette.tooltipBorder,
        textStyle: { color: palette.tooltipText, fontSize: 12 },
      },
      grid: { top: 10, right: 24, bottom: 20, left: 10, containLabel: true },
      xAxis: {
        type: 'value',
        axisLabel: { color: palette.muted, fontSize: 10 },
        splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
      },
      yAxis: {
        type: 'category',
        data: reversed.map((r) =>
          r.operationName.length > 34 ? `${r.operationName.slice(0, 34)}…` : r.operationName
        ),
        axisLabel: { color: palette.text, fontSize: 11, fontFamily: 'monospace' },
        axisLine: { lineStyle: { color: palette.axisLine } },
        axisTick: { show: false },
      },
      series: [
        {
          name: opsMode === 'slow' ? `${t('AvgLatency')} (ms)` : t('Calls'),
          type: 'bar',
          barMaxWidth: 16,
          data: reversed.map((r) => ({
            value: opsMode === 'slow' ? r.avgLatencyMs : r.count,
            endpoint: r.operationName,
            itemStyle: {
              borderRadius: [0, 5, 5, 0],
              color: opsMode === 'slow' ? (r.avgLatencyMs >= (data?.slowThresholdMs ?? 500) ? palette.amber : palette.violet) : palette.blue,
            },
          })),
        },
      ],
    };
  }, [data, opsMode, palette, t]);

  const cpuGaugeOption = useMemo(() => {
    const cpu = Number((data?.runtime?.cpuUsagePercent ?? 0).toFixed(1));
    const color = cpu > 80 ? palette.rose : cpu > 55 ? palette.amber : palette.emerald;
    return {
      series: [
        {
          type: 'gauge',
          startAngle: 210,
          endAngle: -30,
          min: 0,
          max: 100,
          center: ['50%', '56%'],
          radius: '94%',
          progress: { show: true, width: 10, roundCap: true, itemStyle: { color } },
          pointer: { show: false },
          axisLine: { roundCap: true, lineStyle: { width: 10, color: [[1, palette.gridLine]] } },
          axisTick: { show: false },
          splitLine: { show: false },
          axisLabel: { show: false },
          title: { offsetCenter: [0, '32%'], color: palette.muted, fontSize: 11 },
          detail: {
            valueAnimation: true,
            offsetCenter: [0, '-4%'],
            fontSize: 22,
            fontWeight: 700,
            color: palette.text,
            formatter: '{value}%',
          },
          data: [{ value: cpu, name: t('CpuUsage') }],
        },
      ],
    };
  }, [data, palette, t]);

  const rt = data?.runtime;
  const pipe = data?.pipelineStats;

  if (error && !data) {
    return (
      <div className="rl-panel">
        <ErrorState error={error} onRetry={onRetry} />
      </div>
    );
  }

  if (loading && !data) {
    return (
      <div className="rl-panel">
        <LoadingState />
      </div>
    );
  }

  return (
    <div className="space-y-4">
      {/* 6 Enterprise KPI Cards */}
      <div className="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-6 gap-3.5">
        <KpiCard
          label={t('TotalTraces')}
          value={formatCompact(data?.totalTraces ?? 0)}
          sub={`${(data?.rps ?? 0).toFixed(2)} req/s`}
          icon={<Activity className="h-4 w-4" />}
          accent="blue"
          onClick={() => onNavigate('traces')}
        />
        <KpiCard
          label={t('AvgLatency')}
          value={formatDuration(data?.avgLatencyMs ?? 0)}
          sub={`P95 ${formatDuration(data?.p95LatencyMs ?? 0)} · P99 ${formatDuration(data?.p99LatencyMs ?? 0)}`}
          icon={<Clock className="h-4 w-4" />}
          accent="cyan"
          onClick={() => onNavigate('apm')}
        />
        <KpiCard
          label={t('ErrorRate')}
          value={`${(data?.errorRatePercent ?? 0).toFixed(2)}%`}
          sub={`${data?.errorCount ?? 0} ${t('Errors')} · ${data?.slowCount ?? 0} ${t('Slow')}`}
          icon={<AlertOctagon className="h-4 w-4" />}
          accent={(data?.errorRatePercent ?? 0) > 5 ? 'rose' : 'emerald'}
          onClick={() => onNavigate('exceptions')}
        />
        <KpiCard
          label={t('ActiveAlerts')}
          value={String(data?.activeAlerts ?? 0)}
          sub={data?.activeAlerts ? t('AttentionNeeded') : t('HealthyThresholds')}
          icon={<Bell className="h-4 w-4" />}
          accent={(data?.activeAlerts ?? 0) > 0 ? 'amber' : 'emerald'}
          onClick={() => onNavigate('alerts')}
        />
        <KpiCard
          label={t('GcHeap')}
          value={formatBytes(rt?.gcHeapBytes ?? 0)}
          sub={`${t('WorkingSet')}: ${formatBytes(rt?.workingSetBytes ?? 0)}`}
          icon={<Cpu className="h-4 w-4" />}
          accent="violet"
          onClick={() => onNavigate('metrics')}
        />
        <KpiCard
          label={t('PipelineHealth')}
          value={formatCompact(pipe?.processedCount ?? 0)}
          sub={`${t('Dropped')}: ${pipe?.droppedCount ?? 0} · Q: ${pipe?.currentQueueDepth ?? 0}`}
          icon={<Zap className="h-4 w-4" />}
          accent={(pipe?.droppedCount ?? 0) > 0 ? 'amber' : 'emerald'}
          onClick={() => onNavigate('settings')}
        />
      </div>

      {/* Main Chart Row: Latency & Throughput Timeline + Category Donut */}
      <div className="grid grid-cols-1 xl:grid-cols-12 gap-4">
        <div className="rl-panel xl:col-span-8 flex flex-col">
          <div className="rl-panel-header-tall">
            <div className="min-w-0">
              <h2 className="truncate text-xs font-semibold text-ink-primary">{t('LatencyTimeline')}</h2>
              <p className="truncate text-[11px] text-ink-muted">{t('TimelineSub')}</p>
            </div>
            <div className="flex shrink-0 items-center gap-3 text-[11px]">
              <span className="inline-flex items-center gap-1.5 text-ink-secondary whitespace-nowrap">
                <span className="h-2 w-2 rounded-full bg-blue-500" /> OK
              </span>
              <span className="inline-flex items-center gap-1.5 text-ink-secondary whitespace-nowrap capitalize">
                <span className="h-2 w-2 rounded-full bg-amber-500" /> {t('Slow')}
              </span>
              <span className="inline-flex items-center gap-1.5 text-ink-secondary whitespace-nowrap">
                <span className="h-2 w-2 rounded-full bg-rose-500" /> {t('StatusErr')}
              </span>
            </div>
          </div>
          <div className="p-3 flex-1">
            {(data?.recentTimeline?.length ?? 0) > 0 ? (
              <EChart
                option={timelineOption}
                height={270}
                onClick={(params) => {
                  const d = params.data as { traceId?: string } | undefined;
                  if (d?.traceId) onInspectTrace(d.traceId);
                }}
              />
            ) : (
              <EmptyState icon={<Activity className="h-5 w-5" />} title={t('NoTimelineData')} />
            )}
          </div>
        </div>

        <div className="rl-panel xl:col-span-4 flex flex-col">
          <div className="rl-panel-header-tall">
            <div className="min-w-0">
              <h2 className="truncate text-xs font-semibold text-ink-primary">{t('CategoryDistribution')}</h2>
              <p className="truncate text-[11px] text-ink-muted">
                {data?.categoryBreakdown?.length ?? 0} {t('ColCategory').toLowerCase()}
              </p>
            </div>
            <Badge tone="info">{data?.categoryBreakdown?.length ?? 0}</Badge>
          </div>
          <div className="p-3 flex-1 flex items-center justify-center">
            {(data?.categoryBreakdown?.length ?? 0) > 0 ? (
              <EChart option={categoryOption} height={270} />
            ) : (
              <EmptyState icon={<Gauge className="h-5 w-5" />} title={t('NoData')} />
            )}
          </div>
        </div>
      </div>

      {/* Second Row: Top Endpoints Ranking + Runtime Health Gauge */}
      <div className="grid grid-cols-1 xl:grid-cols-12 gap-4">
        <div className="rl-panel xl:col-span-7 flex flex-col">
          <div className="rl-panel-header-tall flex-wrap sm:flex-nowrap">
            <div className="min-w-0">
              <h2 className="truncate text-xs font-semibold text-ink-primary">
                {opsMode === 'slow' ? t('TopSlowOps') : t('TopBusiestOps')}
              </h2>
              <p className="truncate text-[11px] text-ink-muted">{t('TopSlowSub')}</p>
            </div>
            <div className="flex shrink-0 rounded-lg border border-borderc-subtle bg-surface-2 p-0.5 text-[11px]">
              <button
                type="button"
                onClick={() => setOpsMode('slow')}
                className={`rounded-md px-2.5 py-1 font-medium whitespace-nowrap transition-colors ${opsMode === 'slow' ? 'bg-brand text-white shadow-sm' : 'text-ink-secondary hover:text-ink-primary'
                  }`}
              >
                {t('TopSlowOps')}
              </button>
              <button
                type="button"
                onClick={() => setOpsMode('busiest')}
                className={`rounded-md px-2.5 py-1 font-medium whitespace-nowrap transition-colors ${opsMode === 'busiest' ? 'bg-brand text-white shadow-sm' : 'text-ink-secondary hover:text-ink-primary'
                  }`}
              >
                {t('TopBusiestOps')}
              </button>
            </div>
          </div>
          <div className="p-3 flex-1 flex items-center">
            {(opsMode === 'slow' ? data?.topSlowOperations : data?.topBusiestOperations)?.length ? (
              <EChart
                option={opsOption}
                height={235}
                onClick={(params) => {
                  const d = params.data as { endpoint?: string } | undefined;
                  if (d?.endpoint) onNavigate('traces', d.endpoint);
                }}
              />
            ) : (
              <div className="w-full">
                <EmptyState icon={<Clock className="h-5 w-5" />} title={t('NoSlowOpsData')} />
              </div>
            )}
          </div>
        </div>

        <div className="rl-panel xl:col-span-5 flex flex-col">
          <div className="rl-panel-header-tall">
            <div className="min-w-0">
              <h2 className="truncate text-xs font-semibold text-ink-primary">{t('RuntimeHealth')}</h2>
              <p className="truncate font-mono text-[11px] text-ink-muted">{rt?.storageMode || 'InMemory'}</p>
            </div>
            <span className="shrink-0 rounded-md border border-borderc-subtle bg-surface-2 px-2 py-0.5 font-mono text-[11px] text-ink-secondary">
              {rt?.frameworkDescription || '.NET'}
            </span>
          </div>
          <div className="p-4 grid grid-cols-1 sm:grid-cols-2 gap-4 items-center flex-1">
            <div>
              <EChart option={cpuGaugeOption} height={195} />
            </div>
            <div className="space-y-2 text-xs">
              <div className="flex items-center justify-between rounded-lg border border-borderc-subtle bg-surface-2/80 px-3 py-2">
                <span className="text-ink-muted">{t('Threads')}</span>
                <strong className="font-mono tabular-nums">{rt?.threadCount ?? 0}</strong>
              </div>
              <div className="flex items-center justify-between rounded-lg border border-borderc-subtle bg-surface-2/80 px-3 py-2">
                <span className="text-ink-muted">{t('ThreadQueue')}</span>
                <strong className="font-mono tabular-nums">{rt?.pendingWorkItems ?? 0}</strong>
              </div>
              <div className="flex items-center justify-between rounded-lg border border-borderc-subtle bg-surface-2/80 px-3 py-2">
                <span className="text-ink-muted">GC (0 / 1 / 2)</span>
                <strong className="font-mono tabular-nums">
                  {rt?.gen0Collections ?? 0} / {rt?.gen1Collections ?? 0} / {rt?.gen2Collections ?? 0}
                </strong>
              </div>
              <div className="flex items-center justify-between rounded-lg border border-borderc-subtle bg-surface-2/80 px-3 py-2">
                <span className="text-ink-muted">{t('Uptime')}</span>
                <strong className="font-mono tabular-nums">{formatUptime(rt?.uptimeSeconds ?? 0)}</strong>
              </div>
              <div className="flex items-center justify-between rounded-lg border border-borderc-subtle bg-surface-2/80 px-3 py-2">
                <span className="text-ink-muted">{t('Sampling')}</span>
                <strong className="font-mono tabular-nums">{((rt?.samplingRate ?? 1) * 100).toFixed(0)}%</strong>
              </div>
            </div>
          </div>
        </div>
      </div>

      {/* Bottom Row: Recent Errors & Recent Alerts */}
      <div className="grid grid-cols-1 lg:grid-cols-2 gap-4">
        <div className="rl-panel flex flex-col overflow-hidden">
          <div className="rl-panel-header">
            <h2 className="text-xs font-semibold text-ink-primary flex items-center gap-1.5">
              <AlertTriangle className="h-3.5 w-3.5 text-rose-600 dark:text-rose-400" />
              {t('RecentErrors')}
            </h2>
            <button type="button" className="text-[11px] font-medium text-brand hover:underline whitespace-nowrap" onClick={() => onNavigate('exceptions')}>
              {t('ViewAll')}
            </button>
          </div>
          {(data?.recentErrors?.length ?? 0) > 0 ? (
            <div className="divide-y divide-borderc-subtle">
              {data!.recentErrors.slice(0, 5).map((err, i) => (
                <button
                  key={`${err.traceId}-${i}`}
                  type="button"
                  onClick={() => onInspectTrace(err.traceId)}
                  className="flex w-full items-center justify-between gap-3 px-4 py-3 text-start hover:bg-surface-2/70 transition-colors"
                >
                  <div className="min-w-0 flex-1">
                    <div className="flex items-center gap-2">
                      <Badge tone="error">{err.exceptionType}</Badge>
                      <span className="truncate font-mono text-xs text-ink-primary">{err.operationName}</span>
                    </div>
                    <div className="mt-1 truncate text-[11px] text-ink-secondary">{err.message}</div>
                  </div>
                  <span className="shrink-0 font-mono text-[11px] tabular-nums text-ink-muted">
                    {formatShortTime(err.timestampUtc)}
                  </span>
                </button>
              ))}
            </div>
          ) : (
            <div className="flex flex-1 items-center justify-center p-8 text-center text-xs text-ink-muted">
              {t('HealthyThresholds')}
            </div>
          )}
        </div>

        <div className="rl-panel flex flex-col overflow-hidden">
          <div className="rl-panel-header">
            <h2 className="text-xs font-semibold text-ink-primary flex items-center gap-1.5">
              <Bell className="h-3.5 w-3.5 text-amber-600 dark:text-amber-400" />
              {t('ActiveAlerts')}
            </h2>
            <button type="button" className="text-[11px] font-medium text-brand hover:underline whitespace-nowrap" onClick={() => onNavigate('alerts')}>
              {t('AlertsTitle')}
            </button>
          </div>
          {(data?.recentAlerts?.length ?? 0) > 0 ? (
            <div className="divide-y divide-borderc-subtle">
              {data!.recentAlerts.slice(0, 5).map((al) => (
                <div key={al.id} className="flex items-center justify-between gap-3 px-4 py-3">
                  <div className="min-w-0 flex-1">
                    <div className="flex items-center gap-2">
                      <Badge tone={severityTone(al.severity)}>{al.severity}</Badge>
                      <span className="truncate text-xs font-semibold text-ink-primary">{al.ruleName}</span>
                    </div>
                    <div className="mt-1 truncate text-[11px] text-ink-secondary" title={al.message}>{al.message}</div>
                  </div>
                  {al.traceId && (
                    <button
                      type="button"
                      className="rl-btn h-7 px-2.5 text-[11px] shrink-0"
                      onClick={() => onInspectTrace(al.traceId!)}
                    >
                      {t('ViewTrace')}
                    </button>
                  )}
                </div>
              ))}
            </div>
          ) : (
            <div className="flex flex-1 items-center justify-center p-8 text-center text-xs text-ink-muted">
              {t('NoAlerts')}
            </div>
          )}
        </div>
      </div>
    </div>
  );
};
