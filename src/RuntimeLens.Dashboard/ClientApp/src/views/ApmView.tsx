import React, { useMemo, useState } from 'react';
import { Activity, Clock, Globe, TriangleAlert } from 'lucide-react';
import type { ApmResponse, OperationStats } from '../types';
import { useChartPalette } from '../components/EChart';
import { OperationTable } from '../components/OperationTable';
import { SeriesPanels, useSeriesPoints } from '../components/SeriesCharts';
import { EmptyState, KpiCard, Panel, QueryView, SearchInput } from '../components/UiPrimitives';
import { getBootConfig } from '../lib/config';
import { formatDuration, formatNumber, formatPercent, formatRate, includesText } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { globalFilterParams } from '../lib/timeRange';
import { useQuery } from '../lib/useQuery';
import type { ViewProps } from './viewProps';

const CHART_GROUP = 'apm';

export const ApmView: React.FC<ViewProps> = ({ filters, refreshKey, navigate, selectRange }) => {
  const { t } = usePrefs();
  const query = useQuery<ApmResponse>('/api/apm/endpoints', { ...globalFilterParams(filters), points: useSeriesPoints() }, refreshKey);
  const [search, setSearch] = useState('');
  const operations = useMemo<OperationStats[]>(
    () => (query.data?.endpoints ?? []).filter((e) => includesText(e.endpoint, search) || includesText(e.serviceName, search)).map(({ endpoint, ...stats }) => ({ ...stats, operationName: endpoint })),
    [query.data, search]
  );

  return (
    <QueryView query={query}>
      {(data) => {
        const thresholdMs = getBootConfig().slowThresholdMs;
        return (
          <div className="space-y-4 lg:space-y-5">
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-3 lg:gap-4 2xl:grid-cols-5">
              <KpiCard icon={<Activity className="h-4 w-4" />} label={t('TotalTraces')} value={formatNumber(data.totalRequests)} sub={formatRate(data.rps)} trend={data.series.points.map((p) => p.count)} />
              <KpiCard
                icon={<Clock className="h-4 w-4" />}
                label={t('P95Latency')}
                value={formatDuration(data.p95LatencyMs)}
                sub={`${t('AvgShort')} ${formatDuration(data.avgLatencyMs)} · P99 ${formatDuration(data.p99LatencyMs)}`}
                tone={data.totalRequests > 0 && data.p95LatencyMs >= thresholdMs ? 'warn' : 'default'}
                trend={data.series.points.map((p) => p.p95Ms)}
              />
              <KpiCard
                icon={<TriangleAlert className="h-4 w-4" />}
                label={t('ErrorRate')}
                value={formatPercent(data.errorRatePercent, 2)}
                sub={t('ErrorCount', { count: formatNumber(data.series.points.reduce((sum, p) => sum + p.errorCount, 0)) })}
                tone={data.errorRatePercent >= 5 ? 'error' : data.errorRatePercent > 0 ? 'warn' : 'default'}
                trend={data.series.points.map((p) => p.errorCount)}
              />
              <StatusPanel distribution={data.statusDistribution} isStale={query.isStale} className="sm:col-span-3 2xl:col-span-2" />
            </div>

            <SeriesPanels series={data.series} group={CHART_GROUP} title={t('RequestsOverTime')} isStale={query.isStale} thresholdMs={thresholdMs} summary={data} onSelectRange={selectRange} />

            <Panel
              title={t('Endpoints')}
              subtitle={t('EndpointsHint')}
              isStale={query.isStale}
              actions={<SearchInput value={search} onChange={setSearch} placeholder={t('FilterEndpointsPlaceholder')} className="w-full sm:w-64" />}
            >
              {operations.length > 0 ? (
                <OperationTable detailed operations={operations} initialSort="impactPercent" onSelect={(op) => navigate('traces', { endpoint: op.operationName }, op.serviceName ? { service: op.serviceName } : undefined)} />
              ) : (
                <EmptyState icon={<Globe className="h-5 w-5" />} title={t(search ? 'NoMatches' : 'NoSlowOpsData')} />
              )}
            </Panel>
          </div>
        );
      }}
    </QueryView>
  );
};

/** Response classes as shares of one bar. The labels below carry names and values, so color is not the only distinction. */
const StatusPanel: React.FC<{ distribution: ApmResponse['statusDistribution']; isStale?: boolean; className?: string }> = ({ distribution, isStale, className }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const total = distribution.s2xx + distribution.s3xx + distribution.s4xx + distribution.s5xx;
  const classes = [
    { code: '2xx', label: t('Status2xx'), count: distribution.s2xx, color: palette.ok },
    { code: '3xx', label: t('Status3xx'), count: distribution.s3xx, color: palette.series[0] },
    { code: '4xx', label: t('Status4xx'), count: distribution.s4xx, color: palette.warn },
    { code: '5xx', label: t('Status5xx'), count: distribution.s5xx, color: palette.crit },
  ];
  return (
    <Panel isPlain title={t('StatusDistribution')} isStale={isStale} className={className} bodyClassName="@container flex flex-1 flex-col justify-center px-4 pt-1 pb-3.5">
      <div className="flex h-2.5 gap-0.5 overflow-hidden rounded-full bg-surface-2" aria-hidden>
        {classes
          .filter((c) => c.count > 0)
          .map((c) => (
            <div key={c.code} style={{ flexGrow: c.count, minWidth: 4, backgroundColor: c.color }} />
          ))}
      </div>
      <dl className="mt-3 grid grid-cols-2 gap-x-3 gap-y-2 @lg:grid-cols-4">
        {classes.map((c) => (
          <div key={c.code} className="min-w-0">
            <dt className="flex items-center gap-1.5 text-2xs text-ink-muted">
              <span className="h-2 w-2 shrink-0 rounded-[2px]" style={{ backgroundColor: c.color }} aria-hidden />
              <span className="truncate">
                <span dir="ltr">{c.code}</span> · {c.label}
              </span>
            </dt>
            <dd className="mt-0.5 text-sm font-semibold tabular-nums">
              {formatNumber(c.count)} <span className="text-xs font-normal text-ink-muted">{formatPercent(total > 0 ? (c.count / total) * 100 : 0)}</span>
            </dd>
          </div>
        ))}
      </dl>
    </Panel>
  );
};
