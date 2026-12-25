import React, { useMemo, useState } from 'react';
import { ArrowRight, Cable, ChevronDown } from 'lucide-react';
import type { DependenciesResponse, DependencyStats } from '../types';
import { OperationTable, sortBy, SortHeader, type SortState } from '../components/OperationTable';
import { SeriesPanels, useSeriesPoints } from '../components/SeriesCharts';
import { EmptyState, ErrorRate, MeterBar, Panel, QueryView, SearchInput } from '../components/UiPrimitives';
import { formatDuration, formatNumber, formatPercent, formatRate, includesText } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { getNodeIcon, getSystemName, getTypeLabel } from '../lib/telemetry';
import { globalFilterParams } from '../lib/timeRange';
import { useQuery } from '../lib/useQuery';
import type { ViewProps } from './viewProps';

const CHART_GROUP = 'dependencies';
type DependencyKey = 'target' | 'count' | 'avgLatencyMs' | 'p95LatencyMs' | 'errorRatePercent' | 'impactPercent';

export const DependenciesView: React.FC<ViewProps> = ({ filters, refreshKey, params, setParams, navigate, selectRange }) => {
  const { t } = usePrefs();
  const query = useQuery<DependenciesResponse>('/api/dependencies', { ...globalFilterParams(filters), points: useSeriesPoints() }, refreshKey);
  const [search, setSearch] = useState('');
  const [sort, setSort] = useState<SortState<DependencyKey>>({ key: 'impactPercent', descending: true });
  const [expanded, setExpanded] = useState('');

  const dependencies = useMemo(
    () => sortBy((query.data?.dependencies ?? []).filter((d) => (!params.type || d.type === params.type) && [d.target, d.name, getSystemName(d.system), ...d.services].some((part) => includesText(part, search))), sort),
    [query.data, params.type, search, sort]
  );
  const showTraces = (dependency: DependencyStats, endpoint = '') => navigate('traces', { dependencySystem: dependency.system, dependencyTarget: dependency.target, includeChildren: 'true', endpoint });

  return (
    <QueryView query={query}>
      {(data) => {
        if (data.dependencies.length === 0) {
          return (
            <section className="rl-panel">
              <EmptyState icon={<Cable className="h-5 w-5" />} title={t('NoDependencies')} subtitle={t('NoDependenciesHint')} />
            </section>
          );
        }
        return (
          <div className="space-y-4 lg:space-y-5">
            <div className="grid grid-cols-[repeat(auto-fit,minmax(min(100%,15rem),1fr))] gap-3 lg:gap-4">
              {data.types.map((type) => {
                const Icon = getNodeIcon(type.type);
                const isActive = params.type === type.type;
                return (
                  <button
                    key={type.type}
                    type="button"
                    aria-pressed={isActive}
                    onClick={() => setParams({ type: isActive ? '' : type.type })}
                    className={`rl-panel p-4 text-start transition-colors ${isActive ? 'border-brand! ring-1 ring-brand' : 'hover:border-borderc-strong'}`}
                  >
                    <span className="flex items-center gap-2.5 text-xs font-medium text-ink-secondary">
                      <span className="flex h-7 w-7 shrink-0 items-center justify-center rounded-lg bg-brand-soft text-brand">
                        <Icon className="h-4 w-4" aria-hidden />
                      </span>
                      <span className="min-w-0 truncate">{getTypeLabel(type.type, t)}</span>
                    </span>
                    <span className="mt-2.5 flex items-center justify-between gap-2">
                      <span className="text-[1.75rem] leading-none font-semibold tracking-tight tabular-nums">{formatNumber(type.count)}</span>
                      <ErrorRate percent={type.errorRatePercent} />
                    </span>
                    <span className="mt-1.5 block text-2xs text-ink-muted">
                      {t('AvgShort')} {formatDuration(type.avgLatencyMs)} · P95 {formatDuration(type.p95LatencyMs)}
                    </span>
                    <span className="mt-0.5 block text-2xs text-ink-muted">{t('SlowCallsAbove', { count: formatNumber(type.slowCount), threshold: formatDuration(type.slowThresholdMs) })}</span>
                  </button>
                );
              })}
            </div>

            <SeriesPanels series={data.series} group={CHART_GROUP} title={t('CallsOverTime')} subtitle={t('AllDependencies')} isStale={query.isStale} onSelectRange={selectRange} />

            <Panel
              title={params.type ? getTypeLabel(params.type, t) : t('AllDependencies')}
              subtitle={t('DependenciesHint')}
              isStale={query.isStale}
              actions={<SearchInput value={search} onChange={setSearch} placeholder={t('FilterDependencies')} className="w-full sm:w-64" />}
            >
              {dependencies.length === 0 ? (
                <EmptyState icon={<Cable className="h-5 w-5" />} title={t('NoMatches')} />
              ) : (
                <div className="overflow-x-auto">
                  <table className="rl-table">
                    <thead>
                      <tr>
                        <SortHeader id="target" label={t('Dependency')} sort={sort} onSort={setSort} />
                        <th>{t('UsedBy')}</th>
                        <SortHeader id="count" label={t('Calls')} align="end" sort={sort} onSort={setSort} />
                        <SortHeader id="avgLatencyMs" label={t('AvgShort')} align="end" sort={sort} onSort={setSort} />
                        <SortHeader id="p95LatencyMs" label="P95" align="end" sort={sort} onSort={setSort} />
                        <SortHeader id="errorRatePercent" label={t('ErrorRate')} align="end" sort={sort} onSort={setSort} />
                        <SortHeader id="impactPercent" label={t('Impact')} title={t('ImpactHint')} sort={sort} onSort={setSort} />
                      </tr>
                    </thead>
                    <tbody>
                      {dependencies.map((dependency) => (
                        <DependencyRow key={dependency.id} dependency={dependency} isExpanded={expanded === dependency.id} onToggle={() => setExpanded((id) => (id === dependency.id ? '' : dependency.id))} onShowTraces={showTraces} />
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </Panel>
          </div>
        );
      }}
    </QueryView>
  );
};

const DependencyRow: React.FC<{ dependency: DependencyStats; isExpanded: boolean; onToggle: () => void; onShowTraces: (dependency: DependencyStats, endpoint?: string) => void }> = ({ dependency, isExpanded, onToggle, onShowTraces }) => {
  const { t } = usePrefs();
  const Icon = getNodeIcon(dependency.type);
  const title = dependency.name || dependency.target || getSystemName(dependency.system);
  return (
    <>
      <tr className="cursor-pointer" onClick={onToggle}>
        <td className="w-full max-w-0 min-w-64 3xl:w-[34%]">
          <button type="button" aria-expanded={isExpanded} className="flex w-full items-center gap-2.5 text-start">
            <ChevronDown className={`h-3.5 w-3.5 shrink-0 text-ink-muted transition-transform ${isExpanded ? '' : '-rotate-90 rtl:rotate-90'}`} aria-hidden />
            <Icon className="h-4 w-4 shrink-0 text-ink-muted" aria-hidden />
            <span className="min-w-0">
              <span className="block truncate font-semibold" title={title}>
                {title}
              </span>
              <span className="block truncate text-2xs text-ink-muted">{[getSystemName(dependency.system), dependency.target !== title ? dependency.target : ''].filter(Boolean).join(' · ')}</span>
            </span>
          </button>
        </td>
        <td className="max-w-52 truncate text-ink-secondary" title={dependency.services.join(', ')}>
          {dependency.services.join(', ')}
        </td>
        <td className="text-end whitespace-nowrap tabular-nums">
          {formatNumber(dependency.count)}
          <div className="text-2xs text-ink-muted">{formatRate(dependency.rps)}</div>
        </td>
        <td className="text-end whitespace-nowrap tabular-nums">{formatDuration(dependency.avgLatencyMs)}</td>
        <td className="text-end font-semibold whitespace-nowrap tabular-nums">{formatDuration(dependency.p95LatencyMs)}</td>
        <td className="text-end tabular-nums">
          <ErrorRate percent={dependency.errorRatePercent} />
        </td>
        <td className="min-w-28">
          <div className="flex items-center gap-2">
            <MeterBar percent={dependency.impactPercent} className="min-w-12 flex-1" />
            <span className="w-11 text-end text-2xs text-ink-secondary tabular-nums">{formatPercent(dependency.impactPercent)}</span>
          </div>
        </td>
      </tr>
      {isExpanded && (
        <tr className="bg-surface-2/40 hover:bg-surface-2/40!">
          <td colSpan={7} className="p-4!">
            <div className="mb-2 flex items-center justify-between gap-2">
              <span className="text-xs font-semibold">{t('TopOperations')}</span>
              <button type="button" onClick={() => onShowTraces(dependency)} className="inline-flex items-center gap-1 text-xs font-medium text-brand hover:underline">
                {t('ShowCalls')}
                <ArrowRight className="h-3.5 w-3.5 rtl:rotate-180" />
              </button>
            </div>
            <div className="rl-panel overflow-hidden">
              <OperationTable operations={dependency.operations} showCategory={false} onSelect={(op) => onShowTraces(dependency, op.operationName)} />
            </div>
          </td>
        </tr>
      )}
    </>
  );
};
