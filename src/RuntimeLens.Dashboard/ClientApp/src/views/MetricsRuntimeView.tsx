import React, { useEffect, useMemo, useState } from 'react';
import { Activity, Cpu, HardDrive, Layers, Server } from 'lucide-react';
import type { GlobalFilterState, MetricsResponse, RuntimeResponse } from '../types';
import {
  apiGet,
  formatApiError,
  formatBytes,
  formatShortTime,
  formatUptime,
  globalFilterParams,
  isAbortError,
} from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { EChart, useChartPalette } from '../components/EChart';
import { Badge, EmptyState, ErrorState, KpiCard, LoadingState } from '../components/UiPrimitives';
import { SelectDropdown } from '../components/SelectDropdown';

interface MetricsRuntimeViewProps {
  filters: GlobalFilterState;
  refreshTick: number;
}

export const MetricsRuntimeView: React.FC<MetricsRuntimeViewProps> = ({ filters, refreshTick }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const [runtime, setRuntime] = useState<RuntimeResponse | null>(null);
  const [metrics, setMetrics] = useState<MetricsResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [retrySeq, setRetrySeq] = useState(0);
  const [selectedMetric, setSelectedMetric] = useState('');

  useEffect(() => {
    const ctrl = new AbortController();
    setLoading((prev) => prev || (!runtime && !metrics));
    apiGet<RuntimeResponse>('/api/runtime', globalFilterParams(filters), ctrl.signal)
      .then((res) => {
        setRuntime(res);
        setError(null);
      })
      .catch((err) => {
        if (!ctrl.signal.aborted && !isAbortError(err)) {
          setError(formatApiError(err, 'Failed to load runtime metrics'));
        }
      })
      .finally(() => {
        if (!ctrl.signal.aborted) setLoading(false);
      });
    return () => ctrl.abort();
  }, [filters, refreshTick, retrySeq]);

  useEffect(() => {
    const ctrl = new AbortController();
    apiGet<MetricsResponse>(
      '/api/metrics',
      { ...globalFilterParams(filters), name: selectedMetric || undefined },
      ctrl.signal
    )
      .then((res) => {
        setMetrics(res);
        setError(null);
        if (!selectedMetric && res.selected) setSelectedMetric(res.selected);
      })
      .catch((err) => {
        if (!ctrl.signal.aborted && !isAbortError(err)) {
          setError((prev) => prev || formatApiError(err, 'Failed to load metrics'));
        }
      });
    return () => ctrl.abort();
  }, [filters, selectedMetric, refreshTick, retrySeq]);

  const cpuMemOption = useMemo(() => {
    const hist = runtime?.history?.length
      ? runtime.history
      : runtime?.live
        ? [runtime.live]
        : [];
    return {
      tooltip: {
        trigger: 'axis',
        backgroundColor: palette.tooltipBg,
        borderColor: palette.tooltipBorder,
        textStyle: { color: palette.tooltipText, fontSize: 12 },
      },
      legend: { top: 0, textStyle: { color: palette.muted, fontSize: 11 } },
      grid: { top: 34, right: 56, bottom: 26, left: 52 },
      xAxis: {
        type: 'category',
        data: hist.map((h) => formatShortTime(h.timestampUtc)),
        axisLabel: { color: palette.muted, fontSize: 10 },
        axisLine: { lineStyle: { color: palette.axisLine } },
      },
      yAxis: [
        {
          type: 'value',
          name: 'CPU %',
          min: 0,
          max: 100,
          nameTextStyle: { color: palette.muted, fontSize: 10 },
          axisLabel: { color: palette.muted, fontSize: 10 },
          splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
        },
        {
          type: 'value',
          name: 'MB',
          nameTextStyle: { color: palette.muted, fontSize: 10 },
          axisLabel: { color: palette.muted, fontSize: 10 },
          splitLine: { show: false },
        },
      ],
      series: [
        {
          name: t('CpuUsage'),
          type: 'line',
          smooth: 0.35,
          yAxisIndex: 0,
          symbol: 'none',
          lineStyle: { width: 2.2, color: palette.cyan },
          areaStyle: { opacity: 0.16, color: palette.cyan },
          data: hist.map((h) => Number(h.cpuUsagePercent.toFixed(1))),
        },
        {
          name: `${t('GcHeap')} (MB)`,
          type: 'line',
          smooth: 0.35,
          yAxisIndex: 1,
          symbol: 'none',
          lineStyle: { width: 2, color: palette.violet },
          data: hist.map((h) => Number((h.managedHeapBytes / 1048576).toFixed(1))),
        },
        {
          name: `${t('WorkingSet')} (MB)`,
          type: 'line',
          smooth: 0.35,
          yAxisIndex: 1,
          symbol: 'none',
          lineStyle: { width: 2, color: palette.blue, type: 'dashed' },
          data: hist.map((h) => Number((h.workingSetBytes / 1048576).toFixed(1))),
        },
      ],
    };
  }, [runtime, palette, t]);

  const gcThreadOption = useMemo(() => {
    const hist = runtime?.history?.length
      ? runtime.history
      : runtime?.live
        ? [runtime.live]
        : [];
    return {
      tooltip: {
        trigger: 'axis',
        backgroundColor: palette.tooltipBg,
        borderColor: palette.tooltipBorder,
        textStyle: { color: palette.tooltipText, fontSize: 12 },
      },
      legend: { top: 0, textStyle: { color: palette.muted, fontSize: 11 } },
      grid: { top: 34, right: 20, bottom: 26, left: 48 },
      xAxis: {
        type: 'category',
        data: hist.map((h) => formatShortTime(h.timestampUtc)),
        axisLabel: { color: palette.muted, fontSize: 10 },
        axisLine: { lineStyle: { color: palette.axisLine } },
      },
      yAxis: {
        type: 'value',
        axisLabel: { color: palette.muted, fontSize: 10 },
        splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
      },
      series: [
        { name: t('Threads'), type: 'line', smooth: 0.3, symbol: 'none', lineStyle: { width: 2, color: palette.emerald }, data: hist.map((h) => h.threadPoolWorkerThreads) },
        { name: t('ThreadQueue'), type: 'bar', barMaxWidth: 14, itemStyle: { color: palette.amber }, data: hist.map((h) => h.threadPoolQueueLength) },
        { name: 'Gen2 GC', type: 'line', symbol: 'none', lineStyle: { width: 2, color: palette.rose }, data: hist.map((h) => h.gen2Collections) },
      ],
    };
  }, [runtime, palette, t]);

  const customMetricOption = useMemo(() => {
    const pts = metrics?.series ?? [];
    return {
      tooltip: {
        trigger: 'axis',
        backgroundColor: palette.tooltipBg,
        borderColor: palette.tooltipBorder,
        textStyle: { color: palette.tooltipText, fontSize: 12 },
      },
      grid: { top: 20, right: 20, bottom: 26, left: 52 },
      xAxis: {
        type: 'category',
        data: pts.map((p) => formatShortTime(p.timestampUtc)),
        axisLabel: { color: palette.muted, fontSize: 10 },
        axisLine: { lineStyle: { color: palette.axisLine } },
      },
      yAxis: {
        type: 'value',
        axisLabel: { color: palette.muted, fontSize: 10 },
        splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
      },
      series: [
        {
          name: metrics?.selected || 'Metric',
          type: 'line',
          smooth: 0.3,
          symbolSize: 6,
          lineStyle: { width: 2.2, color: palette.blue },
          itemStyle: { color: palette.blue },
          areaStyle: { opacity: 0.16, color: palette.blue },
          data: pts.map((p) => p.value),
        },
      ],
    };
  }, [metrics, palette]);

  const live = runtime?.live;

  if (error && !runtime && !metrics) {
    return (
      <div className="rl-panel">
        <ErrorState error={error} onRetry={() => setRetrySeq((n) => n + 1)} />
      </div>
    );
  }

  if (loading && !runtime && !metrics) {
    return (
      <div className="rl-panel">
        <LoadingState />
      </div>
    );
  }

  return (
    <div className="space-y-4">
      <div className="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-3.5">
        <KpiCard
          label={t('CpuUsage')}
          value={`${(live?.cpuUsagePercent ?? 0).toFixed(1)}%`}
          sub={`${live?.processorCount ?? 0} ${t('LogicalCores')}`}
          icon={<Cpu className="h-4 w-4" />}
          accent="cyan"
        />
        <KpiCard
          label={t('GcHeap')}
          value={formatBytes(live?.managedHeapBytes ?? 0)}
          sub={`Working Set: ${formatBytes(live?.workingSetBytes ?? 0)}`}
          icon={<HardDrive className="h-4 w-4" />}
          accent="violet"
        />
        <KpiCard
          label={t('Threads')}
          value={String(live?.threadPoolWorkerThreads ?? 0)}
          sub={`Queue: ${live?.threadPoolQueueLength ?? 0} · IOCP: ${live?.threadPoolCompletionPortThreads ?? 0}`}
          icon={<Server className="h-4 w-4" />}
          accent="emerald"
        />
        <KpiCard
          label={t('Uptime')}
          value={formatUptime(live?.uptimeSeconds ?? 0)}
          sub={`GC ${live?.gen0Collections ?? 0}/${live?.gen1Collections ?? 0}/${live?.gen2Collections ?? 0}`}
          icon={<Layers className="h-4 w-4" />}
          accent="blue"
        />
      </div>

      <div className="grid grid-cols-1 xl:grid-cols-2 gap-4">
        <div className="rl-panel flex flex-col">
          <div className="rl-panel-header">
            <h2 className="text-xs font-semibold">{t('CpuAndMemory')}</h2>
          </div>
          <div className="p-3 flex-1">
            <EChart option={cpuMemOption} height={250} />
          </div>
        </div>
        <div className="rl-panel flex flex-col">
          <div className="rl-panel-header">
            <h2 className="text-xs font-semibold">{t('GcAndThreads')}</h2>
          </div>
          <div className="p-3 flex-1">
            <EChart option={gcThreadOption} height={250} />
          </div>
        </div>
      </div>

      {/* Custom Metrics Explorer */}
      <div className="rl-panel overflow-hidden">
        <div className="rl-panel-header flex-wrap">
          <div className="flex items-center gap-2">
            <Activity className="h-4 w-4 text-brand" />
            <h2 className="text-xs font-semibold">{t('Metrics')}</h2>
          </div>
          {(metrics?.names?.length ?? 0) > 0 && (
            <SelectDropdown
              size="md"
              align="end"
              searchable
              mono
              value={selectedMetric}
              onChange={setSelectedMetric}
              icon={<Activity className="h-3.5 w-3.5" />}
              options={metrics!.names.map((n) => {
                const latest = metrics!.latest.find((m) => m.name === n);
                return {
                  value: n,
                  label: n,
                  badge: latest?.type,
                };
              })}
              minMenuWidth={240}
              className="w-full sm:w-auto sm:min-w-[220px]"
            />
          )}
        </div>

        {(metrics?.latest?.length ?? 0) > 0 ? (
          <div className="p-4 space-y-4">
            <div className="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-3">
              {metrics!.latest.map((m, idx) => (
                <button
                  key={`${m.name}-${idx}`}
                  type="button"
                  onClick={() => setSelectedMetric(m.name)}
                  className={`flex h-full flex-col justify-between rounded-xl border p-3 text-start transition-all ${selectedMetric === m.name
                    ? 'border-brand bg-brand-soft'
                    : 'border-borderc-subtle bg-surface-2 hover:border-borderc-strong'
                    }`}
                >
                  <div className="flex w-full items-center justify-between gap-2">
                    <span className="font-mono text-xs font-semibold truncate text-ink-primary" title={m.name}>
                      {m.name}
                    </span>
                    <Badge tone="info">{m.type}</Badge>
                  </div>
                  <div className="mt-2 font-mono text-xl font-bold tabular-nums text-ink-primary">
                    {Number.isInteger(m.value) ? m.value : m.value.toFixed(2)}{' '}
                    <span className="text-xs font-normal text-ink-muted">{m.unit}</span>
                  </div>
                </button>
              ))}
            </div>
            {(metrics?.series?.length ?? 0) > 0 && <EChart option={customMetricOption} height={230} />}
          </div>
        ) : (
          <EmptyState icon={<Activity className="h-5 w-5" />} title={t('NoMetrics')} />
        )}
      </div>
    </div>
  );
};
