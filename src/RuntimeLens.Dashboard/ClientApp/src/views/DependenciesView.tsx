import React, { useEffect, useMemo, useState } from 'react';
import { Database, Globe, Layers, Network } from 'lucide-react';
import type { DependenciesResponse, GlobalFilterState } from '../types';
import { apiGet, formatApiError, formatDuration, formatTimestamp, globalFilterParams, isAbortError } from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { EChart, useChartPalette } from '../components/EChart';
import { Badge, EmptyState, ErrorState, KpiCard, LoadingState } from '../components/UiPrimitives';

interface DependenciesViewProps {
  filters: GlobalFilterState;
  refreshTick: number;
  onInspectTrace: (traceId: string) => void;
}

export const DependenciesView: React.FC<DependenciesViewProps> = ({
  filters,
  refreshTick,
  onInspectTrace,
}) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const [data, setData] = useState<DependenciesResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [retrySeq, setRetrySeq] = useState(0);
  const [tab, setTab] = useState<'database' | 'redis' | 'http'>('database');

  useEffect(() => {
    const ctrl = new AbortController();
    setLoading((prev) => prev || !data);
    apiGet<DependenciesResponse>('/api/dependencies', globalFilterParams(filters), ctrl.signal)
      .then((res) => {
        setData(res);
        setError(null);
      })
      .catch((err) => {
        if (!ctrl.signal.aborted && !isAbortError(err)) {
          setError(formatApiError(err, 'Failed to load dependencies'));
        }
      })
      .finally(() => {
        if (!ctrl.signal.aborted) setLoading(false);
      });
    return () => ctrl.abort();
  }, [filters, refreshTick, retrySeq]);

  const breakdownOption = useMemo(() => {
    const db = data?.database;
    const rd = data?.redis;
    const ht = data?.outgoingHttp;
    return {
      tooltip: {
        trigger: 'axis',
        axisPointer: { type: 'shadow' },
        backgroundColor: palette.tooltipBg,
        borderColor: palette.tooltipBorder,
        textStyle: { color: palette.tooltipText, fontSize: 12 },
      },
      legend: { top: 0, textStyle: { color: palette.muted, fontSize: 11 } },
      grid: { top: 32, right: 20, bottom: 24, left: 48 },
      xAxis: {
        type: 'category',
        data: [t('DatabaseQueries'), t('RedisCommands'), t('OutgoingHttp')],
        axisLabel: { color: palette.text, fontSize: 11 },
        axisLine: { lineStyle: { color: palette.axisLine } },
      },
      yAxis: {
        type: 'value',
        axisLabel: { color: palette.muted, fontSize: 10 },
        splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
      },
      series: [
        {
          name: t('Calls'),
          type: 'bar',
          barMaxWidth: 32,
          itemStyle: { color: palette.blue, borderRadius: [5, 5, 0, 0] },
          data: [db?.count ?? 0, rd?.count ?? 0, ht?.count ?? 0],
        },
        {
          name: `${t('AvgLatency')} (ms)`,
          type: 'bar',
          barMaxWidth: 32,
          itemStyle: { color: palette.violet, borderRadius: [5, 5, 0, 0] },
          data: [db?.avgDurationMs ?? 0, rd?.avgDurationMs ?? 0, ht?.avgDurationMs ?? 0],
        },
        {
          name: t('Errors'),
          type: 'bar',
          barMaxWidth: 32,
          itemStyle: { color: palette.rose, borderRadius: [5, 5, 0, 0] },
          data: [db?.errorCount ?? 0, rd?.errorCount ?? 0, ht?.errorCount ?? 0],
        },
      ],
    };
  }, [data, palette, t]);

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
      <div className="grid grid-cols-1 md:grid-cols-3 gap-3.5">
        <KpiCard
          label={t('DatabaseQueries')}
          value={String(data?.database.count ?? 0)}
          sub={`Avg ${formatDuration(data?.database.avgDurationMs ?? 0)} · ${data?.database.slowCount ?? 0} ${t('Slow')} · ${data?.database.errorCount ?? 0} ${t('Errors')}`}
          icon={<Database className="h-4 w-4" />}
          accent="violet"
          onClick={() => setTab('database')}
        />
        <KpiCard
          label={t('RedisCommands')}
          value={String(data?.redis.count ?? 0)}
          sub={`Avg ${formatDuration(data?.redis.avgDurationMs ?? 0)} · ${data?.redis.slowCount ?? 0} ${t('Slow')} · ${data?.redis.errorCount ?? 0} ${t('Errors')}`}
          icon={<Layers className="h-4 w-4" />}
          accent="rose"
          onClick={() => setTab('redis')}
        />
        <KpiCard
          label={t('OutgoingHttp')}
          value={String(data?.outgoingHttp.count ?? 0)}
          sub={`Avg ${formatDuration(data?.outgoingHttp.avgDurationMs ?? 0)} · ${data?.outgoingHttp.errorCount ?? 0} ${t('Errors')}`}
          icon={<Globe className="h-4 w-4" />}
          accent="blue"
          onClick={() => setTab('http')}
        />
      </div>

      <div className="rl-panel overflow-hidden">
        <div className="rl-panel-header">
          <h2 className="text-xs font-semibold flex items-center gap-2">
            <Network className="h-3.5 w-3.5 text-brand" />
            {t('NavDependencies')}
          </h2>
          <Badge tone="neutral">
            {(data?.database.count ?? 0) + (data?.redis.count ?? 0) + (data?.outgoingHttp.count ?? 0)} {t('Calls')}
          </Badge>
        </div>
        <div className="p-3">
          <EChart option={breakdownOption} height={210} />
        </div>
      </div>

      {/* Tabbed Inspection Table */}
      <div className="rl-panel overflow-hidden">
        <div className="flex items-center gap-1 overflow-x-auto border-b border-borderc-subtle px-4 pt-2">
          {[
            { id: 'database' as const, label: `${t('DatabaseQueries')} (${data?.database.count ?? 0})` },
            { id: 'redis' as const, label: `${t('RedisCommands')} (${data?.redis.count ?? 0})` },
            { id: 'http' as const, label: `${t('OutgoingHttp')} (${data?.outgoingHttp.count ?? 0})` },
          ].map((tb) => (
            <button
              key={tb.id}
              type="button"
              onClick={() => setTab(tb.id)}
              className={`border-b-2 px-3 py-2 text-xs font-medium whitespace-nowrap transition-colors ${tab === tb.id
                ? 'border-brand text-brand'
                : 'border-transparent text-ink-secondary hover:text-ink-primary'
                }`}
            >
              {tb.label}
            </button>
          ))}
        </div>

        <div className="overflow-x-auto">
          {tab === 'database' && (
            <table className="rl-table">
              <thead>
                <tr>
                  <th>{t('CommandLabel')} / SQL</th>
                  <th>Database</th>
                  <th className="text-end">{t('ColDuration')}</th>
                  <th>{t('ColStatus')}</th>
                  <th className="text-end">{t('ColDate')}</th>
                </tr>
              </thead>
              <tbody>
                {(data?.database.items?.length ?? 0) > 0 ? (
                  data!.database.items.map((item, idx) => (
                    <tr key={`${item.spanId}-${idx}`} className="cursor-pointer" onClick={() => onInspectTrace(item.traceId)}>
                      <td className="font-mono text-xs max-w-[480px] truncate" title={item.commandText}>{item.commandText}</td>
                      <td className="font-mono text-xs text-ink-secondary">{item.database || item.provider || '—'}</td>
                      <td className="text-end font-mono font-semibold tabular-nums whitespace-nowrap">{formatDuration(item.durationMs)}</td>
                      <td>
                        <Badge tone={item.isSuccess ? 'ok' : 'error'}>
                          {item.isSuccess ? t('StatusOk') : t('StatusErr')}
                        </Badge>
                      </td>
                      <td className="text-end font-mono text-[11px] tabular-nums text-ink-muted whitespace-nowrap">
                        {formatTimestamp(item.timestampUtc)}
                      </td>
                    </tr>
                  ))
                ) : (
                  <tr>
                    <td colSpan={5}>
                      <EmptyState icon={<Database className="h-5 w-5" />} title={t('NoData')} />
                    </td>
                  </tr>
                )}
              </tbody>
            </table>
          )}

          {tab === 'redis' && (
            <table className="rl-table">
              <thead>
                <tr>
                  <th>{t('CommandLabel')}</th>
                  <th>Key</th>
                  <th>{t('ColEndpoint')}</th>
                  <th className="text-end">{t('ColDuration')}</th>
                  <th className="text-end">{t('ColStatus')}</th>
                </tr>
              </thead>
              <tbody>
                {(data?.redis.items?.length ?? 0) > 0 ? (
                  data!.redis.items.map((item, idx) => (
                    <tr key={`${item.spanId}-${idx}`} className="cursor-pointer" onClick={() => onInspectTrace(item.traceId)}>
                      <td className="font-mono font-semibold text-rose-600 dark:text-rose-400">{item.command}</td>
                      <td className="font-mono text-xs">{item.key || '—'}</td>
                      <td className="font-mono text-xs text-ink-secondary">{item.endpoint || '—'}</td>
                      <td className="text-end font-mono tabular-nums whitespace-nowrap">{formatDuration(item.durationMs)}</td>
                      <td className="text-end">
                        <Badge tone={item.isTimeout ? 'warn' : item.isSuccess ? 'ok' : 'error'}>
                          {item.isTimeout ? t('Timeout') : item.isSuccess ? t('StatusOk') : t('StatusErr')}
                        </Badge>
                      </td>
                    </tr>
                  ))
                ) : (
                  <tr>
                    <td colSpan={5}>
                      <EmptyState icon={<Network className="h-5 w-5" />} title={t('NoData')} />
                    </td>
                  </tr>
                )}
              </tbody>
            </table>
          )}

          {tab === 'http' && (
            <table className="rl-table">
              <thead>
                <tr>
                  <th>Method</th>
                  <th>URL</th>
                  <th>{t('ColStatus')}</th>
                  <th className="text-end">{t('ColDuration')}</th>
                  <th className="text-end">{t('ColDate')}</th>
                </tr>
              </thead>
              <tbody>
                {(data?.outgoingHttp.items?.length ?? 0) > 0 ? (
                  data!.outgoingHttp.items.map((item, idx) => (
                    <tr key={`${item.spanId}-${idx}`} className="cursor-pointer" onClick={() => onInspectTrace(item.traceId)}>
                      <td>
                        <Badge tone="info">{item.method}</Badge>
                      </td>
                      <td className="font-mono text-xs max-w-[440px] truncate" title={item.url}>{item.url}</td>
                      <td>
                        <Badge tone={item.statusCode >= 500 || item.isTimeout ? 'error' : item.statusCode >= 400 ? 'warn' : 'ok'}>
                          {item.isTimeout ? t('Timeout') : `HTTP ${item.statusCode}`}
                        </Badge>
                      </td>
                      <td className="text-end font-mono tabular-nums whitespace-nowrap">{formatDuration(item.durationMs)}</td>
                      <td className="text-end font-mono text-[11px] tabular-nums text-ink-muted whitespace-nowrap">
                        {formatTimestamp(item.timestampUtc)}
                      </td>
                    </tr>
                  ))
                ) : (
                  <tr>
                    <td colSpan={5}>
                      <EmptyState icon={<Globe className="h-5 w-5" />} title={t('NoData')} />
                    </td>
                  </tr>
                )}
              </tbody>
            </table>
          )}
        </div>
      </div>
    </div>
  );
};
