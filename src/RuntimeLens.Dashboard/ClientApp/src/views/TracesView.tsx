import React, { useEffect, useState } from 'react';
import { AlertCircle, ArrowRightLeft, Clock, Download, GitBranch, Layers, X } from 'lucide-react';
import type { PagedResult, TraceListItem } from '../types';
import { SortHeader, type SortState } from '../components/OperationTable';
import { Badge, CategoryBadge, Checkbox, EmptyState, ErrorState, FilterChip, LoadingState, MeterBar, Pagination, RemovableChip, SearchInput } from '../components/UiPrimitives';
import { apiUrl } from '../lib/api';
import { hasRolePermission } from '../lib/config';
import { formatBytes, formatDuration, formatNumber, formatRelativeTime, formatTimestamp } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { getCategoryIcon, getCategoryLabel, getSystemName } from '../lib/telemetry';
import { globalFilterParams } from '../lib/timeRange';
import { useDebounced, useQuery } from '../lib/useQuery';
import { TALL, useViewport } from '../lib/viewport';
import type { ViewProps } from './viewProps';

type TraceSort = 'Date' | 'Duration' | 'Memory';

interface TracesViewProps extends ViewProps {
  categories: string[];
  onCompare: (baseSpanId: string, targetSpanId: string) => void;
}

/** Entry points of a service are requests, consumed messages, and background jobs; everything else happens inside of them. */
const ENTRY_CATEGORY = 'HTTP';

export const TracesView: React.FC<TracesViewProps> = ({ filters, refreshKey, params, setParams, inspect, categories, onCompare }) => {
  const { t } = usePrefs();
  const [search, setSearch] = useState(params.query ?? '');
  const query = useDebounced(search.trim());
  const [selected, setSelected] = useState<string[]>([]);

  // Every change of the selection starts at the first page.
  const change = (next: Record<string, string>) => setParams({ page: '', ...next });
  useEffect(() => {
    if (query !== (params.query ?? '')) change({ query });
  }, [query]);
  useEffect(() => {
    if ((params.query ?? '') !== query) setSearch(params.query ?? '');
  }, [params.query]);

  const category = params.category ?? '';
  const isDependencySelected = Boolean(params.dependencySystem || params.dependencyTarget);
  // Calls to databases and other services are never entry points, so these filters always look inside the requests.
  const implicitChildren = isDependencySelected || (category !== '' && category !== ENTRY_CATEGORY);
  const sort: SortState<TraceSort> = { key: (params.sortBy as TraceSort) || 'Date', descending: params.sortDesc !== 'false' };
  const page = Number(params.page) || 1;
  const usualPageSize = useViewport().height >= TALL ? 50 : 25;
  const pageSize = Number(params.pageSize) || usualPageSize;

  const criteria = {
    ...globalFilterParams(filters),
    query: params.query,
    category,
    endpoint: params.endpoint,
    dependencySystem: params.dependencySystem,
    dependencyTarget: params.dependencyTarget,
    includeChildren: implicitChildren || params.includeChildren === 'true' || undefined,
    onlySlow: params.onlySlow === 'true' || undefined,
    onlyErrors: params.onlyErrors === 'true' || undefined,
    sortBy: sort.key,
    sortDesc: sort.descending,
  };
  const result = useQuery<PagedResult<TraceListItem>>('/api/traces', { ...criteria, page, pageSize }, refreshKey);
  const items = result.data?.items ?? [];
  const slowest = Math.max(1, ...items.map((i) => i.durationMs));

  const toggle = (key: string) => change({ [key]: params[key] === 'true' ? '' : 'true' });
  const toggleSelected = (id: string) => setSelected((ids) => (ids.includes(id) ? ids.filter((x) => x !== id) : [...ids.slice(-1), id]));
  const options = category && !categories.includes(category) ? [...categories, category] : categories;
  const hasFilters = Boolean(params.query || category || params.endpoint || isDependencySelected || criteria.onlySlow || criteria.onlyErrors);
  const resetFilters = () => {
    setSearch('');
    change({ query: '', category: '', endpoint: '', dependencySystem: '', dependencyTarget: '', includeChildren: '', onlySlow: '', onlyErrors: '' });
  };

  return (
    <section className="rl-panel flex flex-col overflow-hidden">
      <div className="space-y-2.5 border-b border-borderc-subtle p-3.5">
        <div className="flex flex-wrap items-center gap-2">
          <SearchInput value={search} onChange={setSearch} placeholder={t('SearchPlaceholder')} className="min-w-56 flex-1" />
          <button type="button" aria-pressed={Boolean(criteria.onlyErrors)} onClick={() => toggle('onlyErrors')} className={`rl-btn ${criteria.onlyErrors ? 'rl-chip-active' : ''}`}>
            <AlertCircle className="h-3.5 w-3.5" />
            {t('OnlyErrors')}
          </button>
          <button type="button" aria-pressed={Boolean(criteria.onlySlow)} onClick={() => toggle('onlySlow')} className={`rl-btn ${criteria.onlySlow ? 'rl-chip-active' : ''}`}>
            <Clock className="h-3.5 w-3.5" />
            {t('OnlySlow')}
          </button>
          <button
            type="button"
            aria-pressed={Boolean(criteria.includeChildren)}
            disabled={implicitChildren}
            onClick={() => toggle('includeChildren')}
            title={t('IncludeChildrenHint')}
            className={`rl-btn ${criteria.includeChildren ? 'rl-chip-active' : ''}`}
          >
            <Layers className="h-3.5 w-3.5" />
            {t('IncludeChildren')}
          </button>
          {hasRolePermission('Operator') &&
            (['json', 'csv'] as const).map((format) => (
              <a key={format} href={apiUrl(`/api/export/${format}`, criteria)} className="rl-btn" download title={t(format === 'json' ? 'ExportJson' : 'ExportCsv')}>
                <Download className="h-3.5 w-3.5" />
                {format.toUpperCase()}
              </a>
            ))}
        </div>

        <div className="flex flex-wrap items-center gap-1.5">
          <FilterChip active={category === ''} onClick={() => change({ category: '' })}>
            {t('ShowAll')}
          </FilterChip>
          {options.map((name) => {
            const Icon = getCategoryIcon(name);
            return (
              <FilterChip key={name} active={category === name} onClick={() => change({ category: category === name ? '' : name })}>
                <Icon className="h-3 w-3" aria-hidden />
                {getCategoryLabel(name, t)}
              </FilterChip>
            );
          })}
          {params.endpoint && <RemovableChip label={t('ColOperation')} value={params.endpoint} onRemove={() => change({ endpoint: '' })} />}
          {isDependencySelected && (
            <RemovableChip
              label={t('Dependency')}
              value={[getSystemName(params.dependencySystem), params.dependencyTarget].filter(Boolean).join(' · ')}
              onRemove={() => change({ dependencySystem: '', dependencyTarget: '', includeChildren: '' })}
            />
          )}
        </div>
      </div>

      <div className={`overflow-x-auto transition-opacity ${result.isStale ? 'opacity-50' : ''}`}>
        <table className="rl-table">
          <thead>
            <tr>
              <th className="w-10">
                <span className="sr-only">{t('CompareBtn')}</span>
              </th>
              <th>{t('ColOperation')}</th>
              <th>{t('LabelService')}</th>
              <th>{t('ColCategory')}</th>
              <th>{t('ColStatus')}</th>
              <SortHeader id="Duration" label={t('ColDuration')} sort={sort} onSort={(s) => change({ sortBy: s.key, sortDesc: String(s.descending) })} />
              <SortHeader id="Memory" label={t('ColMemory')} align="end" sort={sort} onSort={(s) => change({ sortBy: s.key, sortDesc: String(s.descending) })} />
              <SortHeader id="Date" label={t('ColDate')} align="end" sort={sort} onSort={(s) => change({ sortBy: s.key, sortDesc: String(s.descending) })} />
            </tr>
          </thead>
          <tbody>
            {items.map((item) => (
              <tr key={item.spanId} className="cursor-pointer" onClick={() => inspect(item.spanId)}>
                <td onClick={(event) => event.stopPropagation()}>
                  <Checkbox checked={selected.includes(item.spanId)} onChange={() => toggleSelected(item.spanId)} ariaLabel={`${t('CompareBtn')}: ${item.operationName}`} />
                </td>
                <td className="w-full max-w-0 min-w-64 3xl:w-[45%]">
                  <button type="button" className="block w-full truncate text-start font-mono text-xs font-medium" title={item.operationName}>
                    {item.operationName}
                  </button>
                  {(item.errorMessage || item.detail) && (
                    <div className={`mt-0.5 truncate font-mono text-2xs ${item.errorMessage ? 'text-crit-ink' : 'text-ink-muted'}`} title={item.errorMessage || item.detail}>
                      {item.errorMessage || item.detail}
                    </div>
                  )}
                </td>
                <td className="max-w-44 truncate text-ink-secondary" title={[item.serviceName, item.environment, item.instanceId].filter(Boolean).join(' · ')}>
                  {item.serviceName || '—'}
                </td>
                <td>
                  <CategoryBadge category={item.category} />
                </td>
                <td>
                  <TraceStatus item={item} />
                </td>
                <td className="min-w-40">
                  <div className="flex items-center gap-2">
                    <span className={`w-16 shrink-0 font-semibold whitespace-nowrap tabular-nums ${item.isSlow ? 'text-warn-ink' : ''}`} title={item.isSlow ? t('SlowThreshold') : undefined}>
                      {formatDuration(item.durationMs)}
                    </span>
                    <MeterBar percent={(item.durationMs / slowest) * 100} color={item.hasError ? 'var(--status-crit)' : item.isSlow ? 'var(--status-warn)' : undefined} className="flex-1" />
                  </div>
                </td>
                <td className="text-end whitespace-nowrap text-ink-secondary tabular-nums">{item.memoryAllocatedBytes > 0 ? formatBytes(item.memoryAllocatedBytes) : '—'}</td>
                <td className="text-end whitespace-nowrap text-ink-muted tabular-nums" title={formatRelativeTime(item.startTimestampUtc)}>
                  {formatTimestamp(item.startTimestampUtc)}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
        {items.length === 0 &&
          (result.error ? (
            <ErrorState error={result.error} onRetry={result.reload} compact />
          ) : result.isLoading ? (
            <LoadingState compact />
          ) : (
            <EmptyState
              icon={<GitBranch className="h-5 w-5" />}
              title={t('NoTracesFound')}
              action={
                hasFilters ? (
                  <button type="button" className="rl-btn" onClick={resetFilters}>
                    {t('ResetFilters')}
                  </button>
                ) : undefined
              }
            />
          ))}
      </div>
      {result.data && <Pagination {...result.data} onChange={(p, size) => setParams({ page: p > 1 ? String(p) : '', pageSize: size === usualPageSize ? '' : String(size) })} />}

      {selected.length > 0 && (
        <div className="rl-popover-in fixed inset-x-4 bottom-4 z-40 mx-auto flex w-fit max-w-full flex-wrap items-center gap-3 rounded-xl border border-borderc-strong bg-surface-1 px-4 py-2.5 text-xs shadow-elevated">
          <span className="text-ink-secondary">{selected.length === 2 ? t('CompareReady') : t('SelectToCompare', { count: formatNumber(selected.length) })}</span>
          <button type="button" className="rl-btn-primary" disabled={selected.length !== 2} onClick={() => onCompare(selected[0], selected[1])}>
            <ArrowRightLeft className="h-3.5 w-3.5" />
            {t('CompareBtn')}
          </button>
          <button type="button" className="rl-btn w-8 px-0" onClick={() => setSelected([])} title={t('ClearSelection')} aria-label={t('ClearSelection')}>
            <X className="h-3.5 w-3.5" />
          </button>
        </div>
      )}
    </section>
  );
};

export const TraceStatus: React.FC<{ item: Pick<TraceListItem, 'httpStatusCode' | 'hasError'> }> = ({ item }) => {
  const { t } = usePrefs();
  if (item.httpStatusCode) return <Badge tone={item.hasError ? 'error' : item.httpStatusCode >= 400 ? 'warn' : 'ok'}>{item.httpStatusCode}</Badge>;
  return <Badge tone={item.hasError ? 'error' : 'ok'}>{t(item.hasError ? 'StatusErr' : 'StatusOk')}</Badge>;
};
