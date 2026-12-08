import React, { useEffect, useMemo, useState } from 'react';
import { Globe } from 'lucide-react';
import type { ApmResponse, GlobalFilterState } from '../types';
import { apiGet, formatApiError, formatBytes, formatDuration, globalFilterParams, isAbortError } from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { EChart, useChartPalette } from '../components/EChart';
import { Badge, EmptyState, ErrorState, LoadingState, SearchInput } from '../components/UiPrimitives';

interface ApmViewProps {
  filters: GlobalFilterState;
  refreshTick: number;
  onDrillDownEndpoint: (endpoint: string) => void;
}

export const ApmView: React.FC<ApmViewProps> = ({ filters, refreshTick, onDrillDownEndpoint }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const [data, setData] = useState<ApmResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [retrySeq, setRetrySeq] = useState(0);
  const [search, setSearch] = useState('');

  useEffect(() => {
    const ctrl = new AbortController();
    setLoading((prev) => prev || !data);
    apiGet<ApmResponse>('/api/apm/endpoints', globalFilterParams(filters), ctrl.signal)
      .then((res) => {
        setData(res);
        setError(null);
      })
      .catch((err) => {
        if (!ctrl.signal.aborted && !isAbortError(err)) {
          setError(formatApiError(err, 'Failed to load APM endpoints'));
        }
      })
      .finally(() => {
        if (!ctrl.signal.aborted) setLoading(false);
      });
    return () => ctrl.abort();
  }, [filters, refreshTick, retrySeq]);

  const filteredEndpoints = useMemo(() => {
    const list = data?.endpoints ?? [];
    if (!search.trim()) return list;
    const q = search.toLowerCase();
    return list.filter((e) => e.endpoint.toLowerCase().includes(q));
  }, [data, search]);

  const statusOption = useMemo(() => {
    const sd = data?.statusDistribution ?? { s2xx: 0, s3xx: 0, s4xx: 0, s5xx: 0 };
    return {
      tooltip: {
        trigger: 'item',
        backgroundColor: palette.tooltipBg,
        borderColor: palette.tooltipBorder,
        textStyle: { color: palette.tooltipText, fontSize: 12 },
      },
      legend: { bottom: 0, icon: 'circle', itemWidth: 8, itemHeight: 8, textStyle: { color: palette.muted, fontSize: 11 } },
      title: {
        text: String(data?.totalRequests ?? 0),
        subtext: t('ColRequests'),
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
          data: [
            { name: '2xx OK', value: sd.s2xx, itemStyle: { color: palette.emerald } },
            { name: '3xx Redirect', value: sd.s3xx, itemStyle: { color: palette.cyan } },
            { name: '4xx Client', value: sd.s4xx, itemStyle: { color: palette.amber } },
            { name: '5xx Server', value: sd.s5xx, itemStyle: { color: palette.rose } },
          ].filter((x) => x.value > 0),
        },
      ],
    };
  }, [data, palette, t]);

  const percentileOption = useMemo(() => {
    const top = filteredEndpoints.slice(0, 8);
    return {
      tooltip: {
        trigger: 'axis',
        axisPointer: { type: 'shadow' },
        backgroundColor: palette.tooltipBg,
        borderColor: palette.tooltipBorder,
        textStyle: { color: palette.tooltipText, fontSize: 12 },
      },
      legend: { top: 0, textStyle: { color: palette.muted, fontSize: 11 } },
      grid: { top: 32, right: 16, bottom: 32, left: 48 },
      xAxis: {
        type: 'category',
        data: top.map((e) => (e.endpoint.length > 22 ? `${e.endpoint.slice(0, 22)}…` : e.endpoint)),
        axisLabel: { color: palette.muted, fontSize: 10, fontFamily: 'monospace' },
        axisLine: { lineStyle: { color: palette.axisLine } },
      },
      yAxis: {
        type: 'value',
        name: 'ms',
        nameTextStyle: { color: palette.muted, fontSize: 10 },
        axisLabel: { color: palette.muted, fontSize: 10 },
        splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
      },
      series: [
        { name: 'P50', type: 'bar', barMaxWidth: 14, itemStyle: { color: palette.blue, borderRadius: [4, 4, 0, 0] }, data: top.map((e) => e.p50LatencyMs) },
        { name: 'P95', type: 'bar', barMaxWidth: 14, itemStyle: { color: palette.amber, borderRadius: [4, 4, 0, 0] }, data: top.map((e) => e.p95LatencyMs) },
        { name: 'P99', type: 'bar', barMaxWidth: 14, itemStyle: { color: palette.rose, borderRadius: [4, 4, 0, 0] }, data: top.map((e) => e.p99LatencyMs) },
      ],
    };
  }, [filteredEndpoints, palette]);

  if (error && !data) {
    return (
      <div className="rl-panel">
        <ErrorState error={error} onRetry={() => setRetrySeq((n) => n + 1)} />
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
      <div className="grid grid-cols-1 xl:grid-cols-12 gap-4">
        <div className="rl-panel xl:col-span-4 flex flex-col">
          <div className="rl-panel-header">
            <h2 className="text-xs font-semibold">{t('StatusDistribution')}</h2>
          </div>
          <div className="p-3 flex-1">
            {(data?.totalRequests ?? 0) > 0 ? (
              <EChart option={statusOption} height={260} />
            ) : (
              <EmptyState icon={<Globe className="h-5 w-5" />} title={t('NoData')} />
            )}
          </div>
        </div>

        <div className="rl-panel xl:col-span-8 flex flex-col">
          <div className="rl-panel-header">
            <h2 className="text-xs font-semibold">{t('LatencyPercentiles')}</h2>
          </div>
          <div className="p-3 flex-1">
            {filteredEndpoints.length > 0 ? (
              <EChart option={percentileOption} height={260} />
            ) : (
              <EmptyState icon={<Globe className="h-5 w-5" />} title={t('NoSlowOpsData')} />
            )}
          </div>
        </div>
      </div>

      {/* Route-Template Endpoints Table */}
      <div className="rl-panel overflow-hidden">
        <div className="rl-panel-header flex-wrap">
          <h2 className="text-xs font-semibold">
            HTTP / APM Endpoints ({filteredEndpoints.length})
          </h2>
          <SearchInput
            value={search}
            onChange={setSearch}
            placeholder={t('FilterEndpointsPlaceholder')}
            size="sm"
            className="w-full sm:w-64"
          />
        </div>
        <div className="overflow-x-auto">
          <table className="rl-table">
            <thead>
              <tr>
                <th>{t('ColEndpoint')}</th>
                <th className="text-end">{t('ColRequests')}</th>
                <th className="text-end">RPS</th>
                <th className="text-end">{t('AvgLatency')}</th>
                <th className="text-end">P50</th>
                <th className="text-end">P95</th>
                <th className="text-end">P99</th>
                <th className="text-end">{t('ColErrorRate')}</th>
                <th className="text-end">{t('ColMemory')}</th>
              </tr>
            </thead>
            <tbody>
              {filteredEndpoints.length > 0 ? (
                filteredEndpoints.map((ep) => (
                  <tr
                    key={ep.endpoint}
                    className="cursor-pointer"
                    onClick={() => onDrillDownEndpoint(ep.endpoint)}
                  >
                    <td className="font-mono font-medium text-brand hover:underline max-w-[340px] truncate" title={ep.endpoint}>
                      {ep.endpoint}
                    </td>
                    <td className="text-end font-mono tabular-nums font-semibold">{ep.count}</td>
                    <td className="text-end font-mono tabular-nums text-ink-secondary">{ep.rps.toFixed(2)}</td>
                    <td className="text-end font-mono tabular-nums">{formatDuration(ep.avgLatencyMs)}</td>
                    <td className="text-end font-mono tabular-nums text-ink-secondary">{formatDuration(ep.p50LatencyMs)}</td>
                    <td className="text-end font-mono tabular-nums text-amber-600 dark:text-amber-400">{formatDuration(ep.p95LatencyMs)}</td>
                    <td className="text-end font-mono tabular-nums text-rose-600 dark:text-rose-400">{formatDuration(ep.p99LatencyMs)}</td>
                    <td className="text-end">
                      <Badge tone={ep.errorRatePercent > 5 ? 'error' : ep.errorRatePercent > 0 ? 'warn' : 'ok'}>
                        {ep.errorRatePercent.toFixed(1)}% ({ep.errorCount})
                      </Badge>
                    </td>
                    <td className="text-end font-mono tabular-nums whitespace-nowrap text-ink-secondary">
                      {formatBytes(ep.avgMemoryBytes)}
                    </td>
                  </tr>
                ))
              ) : (
                <tr>
                  <td colSpan={9}>
                    <EmptyState icon={<Globe className="h-5 w-5" />} title={t('NoSlowOpsData')} />
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>
      </div>
    </div>
  );
};
