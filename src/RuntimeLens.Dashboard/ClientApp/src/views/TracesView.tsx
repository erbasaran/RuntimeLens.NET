import React, { useEffect, useState } from 'react';
import {
  AlertCircle,
  ArrowRightLeft,
  ArrowUpDown,
  ChevronLeft,
  ChevronRight,
  Clock,
  Copy,
  Download,
  GitBranch,
  Trash2,
  X,
} from 'lucide-react';
import type { GlobalFilterState, PagedResult, TraceSnapshot } from '../types';
import {
  apiGet,
  apiUrl,
  copyToClipboard,
  formatApiError,
  formatBytes,
  formatDuration,
  formatTimestamp,
  getBootConfig,
  globalFilterParams,
  hasRolePermission,
  isAbortError,
} from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { Badge, categoryTone, Checkbox, EmptyState, ErrorState, LoadingState, SearchInput } from '../components/UiPrimitives';
import { SelectDropdown } from '../components/SelectDropdown';

interface TracesViewProps {
  filters: GlobalFilterState;
  initialEndpointFilter?: string;
  onClearEndpointFilter: () => void;
  refreshTick: number;
  onInspectTrace: (traceId: string) => void;
  onCompare: (baseId: string, targetId: string) => void;
  onRequestClearAll: () => void;
  onNotify: (msg: string, tone?: 'ok' | 'error' | 'info') => void;
}

const CATEGORIES = ['', 'HTTP', 'HttpClient', 'SQL', 'REDIS', 'Method', 'Custom'];

export const TracesView: React.FC<TracesViewProps> = ({
  filters,
  initialEndpointFilter,
  onClearEndpointFilter,
  refreshTick,
  onInspectTrace,
  onCompare,
  onRequestClearAll,
  onNotify,
}) => {
  const { t, dir } = usePrefs();
  const slowMs = getBootConfig().slowThresholdMs;

  const [query, setQuery] = useState('');
  const [debouncedQuery, setDebouncedQuery] = useState('');
  const [category, setCategory] = useState('');
  const [endpointFilter, setEndpointFilter] = useState(initialEndpointFilter || '');
  const [onlySlow, setOnlySlow] = useState(false);
  const [onlyErrors, setOnlyErrors] = useState(false);
  const [sortBy, setSortBy] = useState('Date');
  const [sortDesc, setSortDesc] = useState(true);
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(25);
  const [selectedIds, setSelectedIds] = useState<string[]>([]);
  const [data, setData] = useState<PagedResult<TraceSnapshot> | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [retrySeq, setRetrySeq] = useState(0);

  useEffect(() => {
    if (initialEndpointFilter) {
      setEndpointFilter(initialEndpointFilter);
      setPage(1);
    }
  }, [initialEndpointFilter]);

  useEffect(() => {
    const id = setTimeout(() => {
      setDebouncedQuery(query);
      setPage(1);
    }, 220);
    return () => clearTimeout(id);
  }, [query]);

  useEffect(() => {
    const ctrl = new AbortController();
    setLoading(true);
    apiGet<PagedResult<TraceSnapshot>>(
      '/api/traces',
      {
        ...globalFilterParams(filters),
        query: debouncedQuery,
        category,
        endpoint: endpointFilter,
        onlySlow: onlySlow || undefined,
        onlyErrors: onlyErrors || undefined,
        sortBy,
        sortDesc,
        page,
        pageSize,
      },
      ctrl.signal
    )
      .then((res) => {
        setData(res);
        setError(null);
      })
      .catch((err) => {
        if (!ctrl.signal.aborted && !isAbortError(err)) {
          setError(formatApiError(err, 'Failed to load traces'));
        }
      })
      .finally(() => {
        if (!ctrl.signal.aborted) setLoading(false);
      });
    return () => ctrl.abort();
  }, [filters, debouncedQuery, category, endpointFilter, onlySlow, onlyErrors, sortBy, sortDesc, page, pageSize, refreshTick, retrySeq]);

  const toggleSelect = (id: string) => {
    setSelectedIds((prev) => {
      if (prev.includes(id)) return prev.filter((x) => x !== id);
      if (prev.length >= 2) return [prev[1], id];
      return [...prev, id];
    });
  };

  const items = data?.items ?? [];
  const maxDurInPage = Math.max(1, ...items.map((i) => i.durationMs));

  return (
    <div className="space-y-3.5">
      {/* Pro Filter Toolbar */}
      <div className="rl-panel p-3.5 space-y-3">
        <div className="flex flex-wrap items-center gap-2.5">
          <SearchInput
            value={query}
            onChange={setQuery}
            placeholder={t('SearchPlaceholder')}
            className="flex-1 min-w-[220px]"
          />

          <button
            type="button"
            onClick={() => {
              setOnlySlow((v) => !v);
              setPage(1);
            }}
            className={`rl-btn ${onlySlow ? 'border-amber-500/50 bg-amber-500/15 text-amber-700 dark:text-amber-400' : ''
              }`}
          >
            <Clock className="h-3.5 w-3.5" />
            {t('OnlySlow')}
          </button>

          <button
            type="button"
            onClick={() => {
              setOnlyErrors((v) => !v);
              setPage(1);
            }}
            className={`rl-btn ${onlyErrors ? 'border-rose-500/50 bg-rose-500/15 text-rose-700 dark:text-rose-400' : ''
              }`}
          >
            <AlertCircle className="h-3.5 w-3.5" />
            {t('OnlyErrors')}
          </button>

          <SelectDropdown
            size="md"
            align="end"
            searchable={false}
            value={`${sortBy}:${sortDesc ? 'desc' : 'asc'}`}
            onChange={(val) => {
              const [sb, d] = val.split(':');
              setSortBy(sb);
              setSortDesc(d === 'desc');
              setPage(1);
            }}
            icon={<ArrowUpDown className="h-3.5 w-3.5" />}
            options={[
              { value: 'Date:desc', label: `${t('SortDate')} ↓` },
              { value: 'Date:asc', label: `${t('SortDate')} ↑` },
              { value: 'Duration:desc', label: `${t('SortDuration')} ↓` },
              { value: 'Duration:asc', label: `${t('SortDuration')} ↑` },
              { value: 'Memory:desc', label: `${t('SortMemory')} ↓` },
            ]}
            minMenuWidth={180}
          />

          {hasRolePermission('Operator') && (
            <>
              <a
                href={apiUrl('/api/export/json', {
                  ...globalFilterParams(filters),
                  query: debouncedQuery || undefined,
                  category: category || undefined,
                  endpoint: endpointFilter || undefined,
                  onlySlow: onlySlow || undefined,
                  onlyErrors: onlyErrors || undefined,
                })}
                className="rl-btn"
                download
              >
                <Download className="h-3.5 w-3.5" /> JSON
              </a>
              <a
                href={apiUrl('/api/export/csv', {
                  ...globalFilterParams(filters),
                  query: debouncedQuery || undefined,
                  category: category || undefined,
                  endpoint: endpointFilter || undefined,
                  onlySlow: onlySlow || undefined,
                  onlyErrors: onlyErrors || undefined,
                })}
                className="rl-btn"
                download
              >
                <Download className="h-3.5 w-3.5" /> CSV
              </a>
            </>
          )}
          {hasRolePermission('Admin') && (
            <button type="button" className="rl-btn-danger" onClick={onRequestClearAll}>
              <Trash2 className="h-3.5 w-3.5" /> {t('ClearAll')}
            </button>
          )}
        </div>

        {/* Category Segmented Pills + Active Endpoint Filter */}
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex flex-wrap items-center gap-1.5">
            {CATEGORIES.map((cat) => (
              <button
                key={cat || 'all'}
                type="button"
                onClick={() => {
                  setCategory(cat);
                  setPage(1);
                }}
                className={`rounded-full border px-2.5 py-0.5 text-[11px] font-medium transition-all ${category === cat
                  ? 'border-brand/50 bg-brand-soft text-brand'
                  : 'border-borderc-subtle bg-surface-2 text-ink-secondary hover:text-ink-primary'
                  }`}
              >
                {cat || t('ShowAll')}
              </button>
            ))}

            {endpointFilter && (
              <span className="rl-chip rl-chip-active font-mono">
                {t('ColEndpoint')}: {endpointFilter}
                <button
                  type="button"
                  onClick={() => {
                    setEndpointFilter('');
                    onClearEndpointFilter();
                  }}
                >
                  <X className="h-3 w-3" />
                </button>
              </span>
            )}
          </div>

          <div className="text-[11px] text-ink-muted tabular-nums">
            {data ? `${data.totalCount} ${t('Entries')}` : ''}
          </div>
        </div>
      </div>

      {/* Traces Data Table */}
      <div className="rl-panel overflow-hidden">
        <div className="overflow-x-auto">
          <table className="rl-table">
            <thead>
              <tr>
                <th className="w-10"></th>
                <th>{t('ColOperation')}</th>
                <th>{t('ColCategory')}</th>
                <th>{t('ColStatus')}</th>
                <th className="min-w-[170px]">{t('ColDuration')}</th>
                <th className="text-end">{t('ColMemory')}</th>
                <th>{t('ColTraceId')}</th>
                <th className="text-end">{t('ColDate')}</th>
              </tr>
            </thead>
            <tbody>
              {items.length > 0 ? (
                items.map((tr) => {
                  const isErr = Boolean(tr.exception) || (tr.httpStatusCode != null && tr.httpStatusCode >= 500);
                  const isSlow = tr.durationMs >= slowMs;
                  const barPct = Math.max(4, Math.min(100, (tr.durationMs / maxDurInPage) * 100));
                  const checked = selectedIds.includes(tr.traceId);
                  return (
                    <tr
                      key={`${tr.traceId}-${tr.spanId}`}
                      className="cursor-pointer"
                      onClick={() => onInspectTrace(tr.traceId)}
                    >
                      <td onClick={(e) => e.stopPropagation()}>
                        <Checkbox
                          checked={checked}
                          onChange={() => toggleSelect(tr.traceId)}
                          ariaLabel={`Select ${tr.traceId}`}
                        />
                      </td>
                      <td>
                        <div className="font-mono text-xs font-medium text-ink-primary max-w-[320px] truncate">
                          {tr.operationName}
                        </div>
                        {tr.endpoint && tr.endpoint !== tr.operationName && (
                          <div className="font-mono text-[10px] text-ink-muted truncate max-w-[320px]">
                            {tr.endpoint}
                          </div>
                        )}
                      </td>
                      <td>
                        <Badge tone={categoryTone(tr.category)}>{tr.category}</Badge>
                      </td>
                      <td>
                        {isErr ? (
                          <Badge tone="error">
                            {tr.httpStatusCode ? `HTTP ${tr.httpStatusCode}` : t('StatusErr')}
                          </Badge>
                        ) : tr.httpStatusCode ? (
                          <Badge tone={tr.httpStatusCode >= 400 ? 'warn' : 'ok'}>
                            HTTP {tr.httpStatusCode}
                          </Badge>
                        ) : (
                          <Badge tone="ok">{t('StatusOk')}</Badge>
                        )}
                      </td>
                      <td>
                        <div className="flex items-center gap-2">
                          <span
                            className={`w-16 shrink-0 font-mono text-xs font-semibold tabular-nums ${isErr ? 'text-rose-600 dark:text-rose-400' : isSlow ? 'text-amber-600 dark:text-amber-400' : 'text-ink-primary'
                              }`}
                          >
                            {formatDuration(tr.durationMs)}
                          </span>
                          <div className="h-1.5 flex-1 rounded-full bg-surface-3 overflow-hidden">
                            <div
                              className={`h-full rounded-full ${isErr ? 'bg-rose-500' : isSlow ? 'bg-amber-500' : 'bg-blue-500'
                                }`}
                              style={{ width: `${barPct}%` }}
                            />
                          </div>
                        </div>
                      </td>
                      <td className="text-end font-mono text-xs tabular-nums whitespace-nowrap text-ink-secondary">
                        {formatBytes(tr.memoryAllocatedBytes)}
                      </td>
                      <td onClick={(e) => e.stopPropagation()}>
                        <button
                          type="button"
                          onClick={async () => {
                            await copyToClipboard(tr.traceId);
                            onNotify(t('CopiedToClipboard'), 'ok');
                          }}
                          className="inline-flex items-center gap-1 font-mono text-[11px] text-ink-muted hover:text-brand whitespace-nowrap"
                          title={tr.traceId}
                        >
                          <span>{tr.traceId.slice(0, 12)}</span>
                          <Copy className="h-3 w-3" />
                        </button>
                      </td>
                      <td className="text-end font-mono text-[11px] tabular-nums text-ink-muted whitespace-nowrap">
                        {formatTimestamp(tr.startTimestampUtc)}
                      </td>
                    </tr>
                  );
                })
              ) : (
                <tr>
                  <td colSpan={8}>
                    {error ? (
                      <ErrorState error={error} onRetry={() => setRetrySeq((n) => n + 1)} compact />
                    ) : loading ? (
                      <LoadingState compact />
                    ) : (
                      <EmptyState icon={<GitBranch className="h-5 w-5" />} title={t('NoTracesFound')} />
                    )}
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>

        {/* Pagination */}
        {data && data.totalCount > 0 && (
          <div className="flex flex-wrap items-center justify-between gap-2 border-t border-borderc-subtle px-4 py-2.5 text-xs text-ink-secondary">
            <div className="tabular-nums">
              {t('Page')} <strong>{data.page}</strong> {t('Of')} <strong>{Math.max(1, data.totalPages)}</strong> ·{' '}
              {data.totalCount} {t('Entries')}
            </div>
            <div className="flex items-center gap-2">
              <SelectDropdown
                size="sm"
                align="end"
                searchable={false}
                value={String(pageSize)}
                onChange={(v) => {
                  setPageSize(Number(v));
                  setPage(1);
                }}
                options={[15, 25, 50, 100].map((s) => ({
                  value: String(s),
                  label: `${s} ${t('ItemsPerPage')}`,
                }))}
                minMenuWidth={120}
              />
              <button
                type="button"
                className="rl-btn h-7"
                disabled={page <= 1}
                onClick={() => setPage((p) => Math.max(1, p - 1))}
              >
                <ChevronLeft className={`h-3.5 w-3.5 ${dir === 'rtl' ? 'rotate-180' : ''}`} /> {t('Prev')}
              </button>
              <button
                type="button"
                className="rl-btn h-7"
                disabled={page >= data.totalPages}
                onClick={() => setPage((p) => p + 1)}
              >
                {t('Next')} <ChevronRight className={`h-3.5 w-3.5 ${dir === 'rtl' ? 'rotate-180' : ''}`} />
              </button>
            </div>
          </div>
        )}
      </div>

      {/* Zero-Layout-Shift Floating Bottom Compare Dock */}
      {selectedIds.length > 0 && (
        <div className="rl-popover-in fixed bottom-5 left-1/2 -translate-x-1/2 z-40 flex flex-wrap items-center gap-2.5 rounded-2xl border border-brand/45 bg-surface-1/95 px-4 py-2.5 text-xs shadow-elevated backdrop-blur-md max-w-[94vw]">
          <div className="flex items-center gap-2 font-semibold text-brand">
            <ArrowRightLeft className="h-4 w-4 shrink-0" />
            <span className="whitespace-nowrap">
              {selectedIds.length === 2
                ? t('CompareReady')
                : `${t('SelectToCompare')} (${selectedIds.length}/2)`}
            </span>
          </div>

          <div className="hidden sm:flex items-center gap-1.5">
            {selectedIds.map((id) => (
              <span key={id} className="rl-chip rl-chip-active font-mono text-[10px]">
                {id.slice(0, 10)}
                <button
                  type="button"
                  onClick={() => toggleSelect(id)}
                  className="rounded-full p-0.5 hover:bg-brand/20"
                  aria-label="Remove"
                >
                  <X className="h-2.5 w-2.5" />
                </button>
              </span>
            ))}
          </div>

          <div className="flex items-center gap-1.5">
            <button
              type="button"
              className="rl-btn-primary h-7 px-3"
              disabled={selectedIds.length !== 2}
              onClick={() => onCompare(selectedIds[0], selectedIds[1])}
            >
              <ArrowRightLeft className="h-3.5 w-3.5" /> {t('CompareBtn')}
            </button>
            <button
              type="button"
              className="rl-btn h-7 px-2.5"
              onClick={() => setSelectedIds([])}
              title={t('ClearSelection')}
            >
              <X className="h-3.5 w-3.5" />
            </button>
          </div>
        </div>
      )}
    </div>
  );
};
