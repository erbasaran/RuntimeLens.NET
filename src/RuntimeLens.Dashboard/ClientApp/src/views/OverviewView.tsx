import React, { useState } from 'react';
import { Activity, ArrowRight, Bell, CheckCircle2, Clock, Rocket, TriangleAlert } from 'lucide-react';
import type { OverviewResponse, TopologyResponse, TraceListItem } from '../types';
import { useChartPalette } from '../components/EChart';
import { OperationTable } from '../components/OperationTable';
import { SeriesPanels, useSeriesPoints } from '../components/SeriesCharts';
import { TopologyMap } from '../components/TopologyMap';
import { Badge, CategoryBadge, Delta, EmptyState, ErrorState, KpiCard, LoadingState, MeterBar, Panel, QueryView, Segmented, SeverityBadge } from '../components/UiPrimitives';
import { formatBytes, formatDuration, formatNumber, formatPercent, formatRate, formatRelativeTime, formatTimestamp, formatUptime } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { getCategoryIcon, getCategoryLabel, getCategorySlot, getRuleName } from '../lib/telemetry';
import { globalFilterParams } from '../lib/timeRange';
import { useQuery } from '../lib/useQuery';
import { ULTRA_WIDE, useRowHeight, useViewport } from '../lib/viewport';
import type { ViewProps } from './viewProps';

const CHART_GROUP = 'overview';
const MAP_HEIGHT = 380;
/** From this width, the table has room for all of its columns. */
const DETAILED_TABLE_WIDTH = 2200;

export const OverviewView: React.FC<ViewProps> = ({ filters, refreshKey, navigate, inspect, selectRange }) => {
  const { t } = usePrefs();
  const params = globalFilterParams(filters);
  const { width } = useViewport();
  const mapHeight = useRowHeight(MAP_HEIGHT);
  const overview = useQuery<OverviewResponse>('/api/overview', { ...params, points: useSeriesPoints() }, refreshKey);
  const topology = useQuery<TopologyResponse>('/api/topology', params, refreshKey);
  const [ranking, setRanking] = useState<'slow' | 'busy'>('slow');

  return (
    <QueryView query={overview}>
      {(data) => {
        const { previous, series } = data;
        const counts = series.points.map((p) => p.count);
        const operations = ranking === 'slow' ? data.topSlowOperations : data.topBusiestOperations;
        const signals = (
          <>
            <RecentErrors items={data.recentErrors} limit={width >= ULTRA_WIDE ? 12 : undefined} onSelect={inspect} onShowAll={() => navigate('traces', { onlyErrors: 'true' })} />
            <RecentAlerts data={data} onShowAll={() => navigate('alerts')} />
            <RuntimePanel data={data} onOpen={() => navigate('metrics')} />
          </>
        );
        const content = (
          <div className="min-w-0 space-y-4 lg:space-y-5">
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:gap-4 xl:grid-cols-4">
              <KpiCard
                icon={<Activity className="h-4 w-4" />}
                label={t('TotalTraces')}
                value={formatNumber(data.totalTraces)}
                delta={<Delta current={data.totalTraces} previous={previous?.totalTraces} />}
                sub={formatRate(data.rps)}
                trend={counts}
                onClick={() => navigate('traces')}
              />
              <KpiCard
                icon={<Clock className="h-4 w-4" />}
                label={t('P95Latency')}
                value={formatDuration(data.p95LatencyMs)}
                delta={<Delta current={data.p95LatencyMs} previous={previous?.p95LatencyMs} lowerIsBetter />}
                sub={`${t('AvgShort')} ${formatDuration(data.avgLatencyMs)} · P99 ${formatDuration(data.p99LatencyMs)}`}
                trend={series.points.map((p) => p.p95Ms)}
                tone={data.totalTraces > 0 && data.p95LatencyMs >= data.slowThresholdMs ? 'warn' : 'default'}
                onClick={() => navigate('apm')}
              />
              <KpiCard
                icon={<TriangleAlert className="h-4 w-4" />}
                label={t('ErrorRate')}
                value={formatPercent(data.errorRatePercent, 2)}
                delta={<Delta current={data.errorRatePercent} previous={previous?.errorRatePercent} lowerIsBetter />}
                sub={t('ErrorSummary', { errors: formatNumber(data.errorCount), exceptions: formatNumber(data.exceptionCount) })}
                trend={series.points.map((p) => p.errorCount)}
                tone={data.errorRatePercent >= 5 ? 'error' : data.errorCount > 0 ? 'warn' : 'default'}
                onClick={() => navigate('traces', { onlyErrors: 'true' })}
              />
              <KpiCard
                icon={<Bell className="h-4 w-4" />}
                label={t('ActiveAlerts')}
                value={formatNumber(data.activeAlerts)}
                sub={t(data.activeAlerts > 0 ? 'AttentionNeeded' : 'HealthyThresholds')}
                tone={data.activeAlerts > 0 ? 'error' : 'default'}
                onClick={() => navigate('alerts')}
              />
            </div>

            {data.totalTraces === 0 && (
              <section className="rl-panel">
                <EmptyState icon={<Rocket className="h-5 w-5" />} title={t('NoRequestsTitle')} subtitle={t('NoRequestsHint')} />
              </section>
            )}

            <SeriesPanels series={series} group={CHART_GROUP} title={t('RequestsOverTime')} isStale={overview.isStale} thresholdMs={data.slowThresholdMs} summary={data} onSelectRange={selectRange} />

            <div className="grid grid-cols-1 gap-4 lg:gap-5 xl:grid-cols-3">
              <Panel
                className="xl:col-span-2"
                title={t('NavTopology')}
                isStale={topology.isStale}
                actions={
                  <button type="button" onClick={() => navigate('topology')} className="inline-flex items-center gap-1 text-xs font-medium text-brand hover:underline">
                    {t('OpenTopology')}
                    <ArrowRight className="h-3.5 w-3.5 rtl:rotate-180" />
                  </button>
                }
              >
                {topology.data === null ? (
                  <div className="flex items-center justify-center" style={{ height: mapHeight }}>
                    {topology.error ? <ErrorState error={topology.error} onRetry={topology.reload} compact /> : <LoadingState compact />}
                  </div>
                ) : (
                  <TopologyMap compact topology={topology.data} height={mapHeight} onSelect={(node) => navigate('topology', { node, mode: 'map' })} />
                )}
              </Panel>
              <CategoryPanel data={data} isStale={overview.isStale} onSelect={(category) => navigate('traces', { category })} />
            </div>

            <Panel
              title={t('TopOperations')}
              isStale={overview.isStale}
              actions={
                <Segmented
                  label={t('SortBy')}
                  value={ranking}
                  onChange={setRanking}
                  items={[
                    { id: 'slow', label: t('TopSlowOps') },
                    { id: 'busy', label: t('TopBusiestOps') },
                  ]}
                />
              }
            >
              {operations.length > 0 ? (
                <OperationTable key={ranking} detailed={width >= DETAILED_TABLE_WIDTH} operations={operations} initialSort={ranking === 'slow' ? 'p95LatencyMs' : 'count'} onSelect={(op) => navigate('traces', { endpoint: op.operationName })} />
              ) : (
                <div className="py-10 text-center text-xs text-ink-muted">{t('NoData')}</div>
              )}
            </Panel>

            {width < ULTRA_WIDE && <div className="grid grid-cols-1 gap-4 lg:gap-5 xl:grid-cols-3">{signals}</div>}
          </div>
        );
        if (width < ULTRA_WIDE) return content;
        // What needs attention stays in sight next to the charts instead of below them.
        return (
          <div className="grid grid-cols-[minmax(0,1fr)_28rem] items-start gap-5">
            {content}
            <div className="space-y-5">{signals}</div>
          </div>
        );
      }}
    </QueryView>
  );
};

const CategoryPanel: React.FC<{ data: OverviewResponse; isStale: boolean; onSelect: (category: string) => void }> = ({ data, isStale, onSelect }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const peak = Math.max(1, ...data.categoryBreakdown.map((c) => c.count));
  return (
    <Panel title={t('CategoryDistribution')} subtitle={t('CategoryDistributionHint')} isStale={isStale} bodyClassName="flex flex-1 flex-col p-2.5">
      {data.categoryBreakdown.length === 0 && <div className="py-10 text-center text-xs text-ink-muted">{t('NoData')}</div>}
      {data.categoryBreakdown.map((item) => {
        const Icon = getCategoryIcon(item.category);
        const color = palette.series[getCategorySlot(item.category)];
        return (
          <button key={item.category} type="button" onClick={() => onSelect(item.category)} className="flex max-h-20 w-full flex-1 flex-col justify-center rounded-lg px-2 py-2 text-start hover:bg-surface-2">
            <span className="flex w-full items-center gap-2 text-xs">
              <Icon className="h-3.5 w-3.5 shrink-0" style={{ color }} aria-hidden />
              <span className="min-w-0 flex-1 truncate font-medium text-ink-primary">{getCategoryLabel(item.category, t)}</span>
              {item.errorCount > 0 && <Badge tone="warn">{t('ErrorCount', { count: formatNumber(item.errorCount) })}</Badge>}
              <span className="text-ink-muted tabular-nums">{formatDuration(item.avgLatencyMs)}</span>
              <span className="min-w-12 text-end font-semibold text-ink-primary tabular-nums">{formatNumber(item.count)}</span>
            </span>
            <MeterBar percent={(item.count / peak) * 100} color={color} className="mt-1.5" />
          </button>
        );
      })}
    </Panel>
  );
};

const ShowAll: React.FC<{ onClick: () => void }> = ({ onClick }) => {
  const { t } = usePrefs();
  return (
    <button type="button" onClick={onClick} className="text-xs font-medium text-brand hover:underline">
      {t('ViewAll')}
    </button>
  );
};

const Quiet: React.FC<{ text: string }> = ({ text }) => (
  <div className="flex flex-col items-center gap-2 px-4 py-10 text-center text-xs text-ink-muted">
    <CheckCircle2 className="h-5 w-5 text-ok-ink" aria-hidden />
    {text}
  </div>
);

const RecentErrors: React.FC<{ items: TraceListItem[]; limit?: number; onSelect: (spanId: string) => void; onShowAll: () => void }> = ({ items, limit = 6, onSelect, onShowAll }) => {
  const { t } = usePrefs();
  return (
    <Panel title={t('RecentErrors')} actions={items.length > 0 ? <ShowAll onClick={onShowAll} /> : undefined} bodyClassName="p-1.5">
      {items.length === 0 && <Quiet text={t('NoErrors')} />}
      {items.slice(0, limit).map((item) => (
        <button key={item.spanId} type="button" onClick={() => onSelect(item.spanId)} className="block w-full rounded-lg px-2.5 py-2 text-start hover:bg-surface-2">
          <span className="flex items-center gap-2">
            <span className="min-w-0 flex-1 truncate font-mono text-xs font-medium text-ink-primary" title={item.operationName}>
              {item.operationName}
            </span>
            {item.httpStatusCode ? <Badge tone="error">{item.httpStatusCode}</Badge> : <CategoryBadge category={item.category} />}
          </span>
          <span className="mt-0.5 flex items-center justify-between gap-2 text-2xs text-ink-muted">
            <span className="min-w-0 truncate" title={item.errorMessage}>
              {item.errorMessage || item.exceptionType || item.serviceName}
            </span>
            <span className="shrink-0 tabular-nums" title={formatTimestamp(item.startTimestampUtc)}>
              {formatRelativeTime(item.startTimestampUtc)}
            </span>
          </span>
        </button>
      ))}
    </Panel>
  );
};

const RecentAlerts: React.FC<{ data: OverviewResponse; onShowAll: () => void }> = ({ data, onShowAll }) => {
  const { t } = usePrefs();
  return (
    <Panel title={t('ActiveAlerts')} actions={data.recentAlerts.length > 0 ? <ShowAll onClick={onShowAll} /> : undefined} bodyClassName="p-1.5">
      {data.recentAlerts.length === 0 && <Quiet text={t('HealthyThresholds')} />}
      {data.recentAlerts.map((alert) => (
        <button key={alert.id} type="button" onClick={onShowAll} className="block w-full rounded-lg px-2.5 py-2 text-start hover:bg-surface-2">
          <span className="flex items-center gap-2">
            <span className="min-w-0 flex-1 truncate text-xs font-medium text-ink-primary">{getRuleName(alert, t)}</span>
            <SeverityBadge severity={alert.severity} />
          </span>
          <span className="mt-0.5 flex items-center justify-between gap-2 text-2xs text-ink-muted">
            <span className="min-w-0 truncate" title={alert.message}>
              {alert.message}
            </span>
            <span className="shrink-0">{formatRelativeTime(alert.timestampUtc)}</span>
          </span>
        </button>
      ))}
    </Panel>
  );
};

const RuntimePanel: React.FC<{ data: OverviewResponse; onOpen: () => void }> = ({ data: { runtime, pipelineStats }, onOpen }) => {
  const { t } = usePrefs();
  const rows: Array<[string, string, boolean?]> = [
    [t('CpuUsage'), formatPercent(runtime.cpuUsagePercent), runtime.cpuUsagePercent >= 85],
    [t('WorkingSet'), formatBytes(runtime.workingSetBytes)],
    [t('GcHeap'), formatBytes(runtime.gcHeapBytes)],
    [t('GcPause'), formatPercent(runtime.gcPauseTimePercentage), runtime.gcPauseTimePercentage >= 10],
    [t('ThreadQueue'), formatNumber(runtime.pendingWorkItems), runtime.pendingWorkItems > 100],
    [t('Uptime'), formatUptime(runtime.uptimeSeconds)],
    [t('Dropped'), formatNumber(pipelineStats.droppedCount), pipelineStats.droppedCount > 0],
  ];
  return (
    <Panel title={t('RuntimeHealth')} subtitle={runtime.serviceName} actions={<ShowAll onClick={onOpen} />} bodyClassName="px-4 py-2">
      <dl>
        {rows.map(([label, value, isUnusual]) => (
          <div key={label} className="flex items-center justify-between gap-3 border-b border-borderc-subtle py-2 text-xs last:border-b-0">
            <dt className="text-ink-secondary">{label}</dt>
            <dd className={`font-semibold tabular-nums ${isUnusual ? 'text-warn-ink' : 'text-ink-primary'}`}>{value}</dd>
          </div>
        ))}
      </dl>
    </Panel>
  );
};
