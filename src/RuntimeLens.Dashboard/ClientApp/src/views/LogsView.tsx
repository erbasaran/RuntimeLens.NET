import React, { useEffect, useRef, useState } from 'react';
import {
  ChevronDown,
  ChevronLeft,
  ChevronRight,
  Download,
  FileText,
  Pause,
  Radio,
} from 'lucide-react';
import type { GlobalFilterState, LogRecord, PagedResult } from '../types';
import { apiGet, apiUrl, formatApiError, formatTimestamp, globalFilterParams, hasRolePermission, isAbortError, reportConnectionState } from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { Badge, EmptyState, ErrorState, LoadingState, SearchInput, severityTone } from '../components/UiPrimitives';
import { SelectDropdown } from '../components/SelectDropdown';

interface LogsViewProps {
  filters: GlobalFilterState;
  refreshTick: number;
  onInspectTrace: (traceId: string) => void;
}

const SEVERITIES = ['', 'Trace', 'Debug', 'Information', 'Warning', 'Error', 'Critical'];

function severityAccentBorder(sev: string): string {
  const s = (sev || '').toLowerCase();
  if (s === 'critical' || s === 'error') return 'border-s-2 border-s-rose-500';
  if (s === 'warning') return 'border-s-2 border-s-amber-500';
  if (s === 'information') return 'border-s-2 border-s-blue-500';
  return 'border-s-2 border-s-slate-500/40';
}

export const LogsView: React.FC<LogsViewProps> = ({ filters, refreshTick, onInspectTrace }) => {
  const { t, dir } = usePrefs();
  const [query, setQuery] = useState('');
  const [debouncedQuery, setDebouncedQuery] = useState('');
  const [severity, setSeverity] = useState('');
  const [onlyErrors, setOnlyErrors] = useState(false);
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(50);
  const [data, setData] = useState<PagedResult<LogRecord> | null>(null);
  const [liveMode, setLiveMode] = useState(false);
  const [liveLogs, setLiveLogs] = useState<LogRecord[]>([]);
  const [expandedId, setExpandedId] = useState<string | null>(null);
  const sseRef = useRef<EventSource | null>(null);

  useEffect(() => {
    const id = setTimeout(() => {
      setDebouncedQuery(query);
      setPage(1);
    }, 220);
    return () => clearTimeout(id);
  }, [query]);

  // Paginated historical query
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [retrySeq, setRetrySeq] = useState(0);

  useEffect(() => {
    if (liveMode) return;
    const ctrl = new AbortController();
    setLoading((prev) => prev || !data);
    apiGet<PagedResult<LogRecord>>(
      '/api/logs',
      {
        ...globalFilterParams(filters),
        query: debouncedQuery,
        severity: severity || undefined,
        onlyErrors: onlyErrors || undefined,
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
          setError(formatApiError(err, 'Failed to load logs'));
        }
      })
      .finally(() => {
        if (!ctrl.signal.aborted) setLoading(false);
      });
    return () => ctrl.abort();
  }, [filters, debouncedQuery, severity, onlyErrors, page, pageSize, refreshTick, liveMode, retrySeq]);

  // SSE live log stream (passes same-origin credentials for Basic Auth)
  useEffect(() => {
    if (!liveMode) {
      sseRef.current?.close();
      sseRef.current = null;
      return;
    }

    setError(null);
    const es = new EventSource(apiUrl('/api/logs/stream'), { withCredentials: true });
    sseRef.current = es;
    es.onopen = () => {
      reportConnectionState('connected');
      setError(null);
    };
    es.onmessage = (evt) => {
      try {
        const rec = JSON.parse(evt.data) as LogRecord;
        setLiveLogs((prev) => [rec, ...prev].slice(0, 200));
      } catch {
        // ignore keepalive
      }
    };
    es.onerror = () => {
      reportConnectionState('disconnected');
      setError('Live log stream disconnected');
    };

    return () => {
      es.close();
      sseRef.current = null;
    };
  }, [liveMode]);

  const rows = liveMode
    ? liveLogs.filter((l) => {
      if (severity && l.severity.toLowerCase() !== severity.toLowerCase()) return false;
      if (onlyErrors && !['error', 'critical'].includes(l.severity.toLowerCase())) return false;
      if (debouncedQuery) {
        const needle = debouncedQuery.toLowerCase();
        return (
          l.message.toLowerCase().includes(needle) ||
          l.category.toLowerCase().includes(needle) ||
          (l.traceId || '').toLowerCase().includes(needle)
        );
      }
      return true;
    })
    : data?.items ?? [];

  return (
    <div className="space-y-3.5">
      {/* Pro Filter Bar */}
      <div className="rl-panel p-3.5 space-y-3">
        <div className="flex flex-wrap items-center gap-2.5">
          <SearchInput
            value={query}
            onChange={setQuery}
            placeholder={t('LogSearchPlaceholder')}
            className="flex-1 min-w-[220px]"
          />

          <button
            type="button"
            onClick={() => {
              setLiveMode((v) => {
                if (!v && data?.items) setLiveLogs(data.items.slice(0, 50));
                return !v;
              });
            }}
            className={`rl-btn ${liveMode
              ? 'border-emerald-500/50 bg-emerald-500/15 text-emerald-700 dark:text-emerald-400'
              : ''
              }`}
          >
            {liveMode ? (
              <>
                <Pause className="h-3.5 w-3.5" />
                {t('PauseStream')}
                <span className="h-2 w-2 rounded-full bg-emerald-400 rl-live-dot" />
              </>
            ) : (
              <>
                <Radio className="h-3.5 w-3.5" />
                {t('LiveStream')}
              </>
            )}
          </button>

          {hasRolePermission('Operator') && (
            <>
              <a
                href={apiUrl('/api/logs/export/json', {
                  ...globalFilterParams(filters),
                  query: debouncedQuery || undefined,
                  severity: severity || undefined,
                  onlyErrors: onlyErrors || undefined,
                })}
                className="rl-btn"
                download
              >
                <Download className="h-3.5 w-3.5" /> JSON
              </a>
              <a
                href={apiUrl('/api/logs/export/csv', {
                  ...globalFilterParams(filters),
                  query: debouncedQuery || undefined,
                  severity: severity || undefined,
                  onlyErrors: onlyErrors || undefined,
                })}
                className="rl-btn"
                download
              >
                <Download className="h-3.5 w-3.5" /> CSV
              </a>
            </>
          )}
        </div>

        {/* Severity Multi-Facet Chips */}
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex flex-wrap items-center gap-1.5">
            {SEVERITIES.map((sev) => (
              <button
                key={sev || 'all'}
                type="button"
                onClick={() => {
                  setSeverity(sev);
                  setPage(1);
                }}
                className={`rounded-full border px-2.5 py-0.5 text-[11px] font-medium transition-all ${severity === sev
                  ? 'border-brand/50 bg-brand-soft text-brand'
                  : 'border-borderc-subtle bg-surface-2 text-ink-secondary hover:text-ink-primary'
                  }`}
              >
                {sev || t('AllSeverities')}
              </button>
            ))}

            <button
              type="button"
              onClick={() => {
                setOnlyErrors((v) => !v);
                setPage(1);
              }}
              className={`rounded-full border px-2.5 py-0.5 text-[11px] font-medium transition-all ${onlyErrors
                ? 'border-rose-500/50 bg-rose-500/15 text-rose-700 dark:text-rose-400'
                : 'border-borderc-subtle bg-surface-2 text-ink-secondary hover:text-ink-primary'
                }`}
            >
              {t('OnlyErrors')}
            </button>
          </div>
          <span className="text-[11px] text-ink-muted tabular-nums">
            {liveMode ? `${rows.length} live` : `${data?.totalCount ?? 0} ${t('Entries')}`}
          </span>
        </div>
      </div>

      {/* Log Stream Table */}
      <div className="rl-panel overflow-hidden">
        <div className="overflow-x-auto">
          <table className="rl-table">
            <thead>
              <tr>
                <th className="w-9"></th>
                <th className="w-[155px]">{t('ColDate')}</th>
                <th className="w-[115px]">{t('ColSeverity')}</th>
                <th className="w-[210px]">{t('ColCategory')}</th>
                <th className="min-w-[260px]">{t('ColMessage')}</th>
                <th className="w-[120px] text-end">{t('ColTraceId')}</th>
              </tr>
            </thead>
            <tbody>
              {rows.length > 0 ? (
                rows.map((log, idx) => {
                  const rowKey = log.id || `${log.timestampUtc}-${idx}`;
                  const isExpanded = expandedId === rowKey;
                  return (
                    <React.Fragment key={rowKey}>
                      <tr
                        className={`cursor-pointer ${severityAccentBorder(log.severity)}`}
                        onClick={() => setExpandedId(isExpanded ? null : rowKey)}
                      >
                        <td className="text-ink-muted">
                          <ChevronDown
                            className={`h-3.5 w-3.5 transition-transform ${isExpanded ? 'rotate-180 text-brand' : 'opacity-65'
                              }`}
                          />
                        </td>
                        <td className="font-mono text-[11px] tabular-nums text-ink-muted whitespace-nowrap">
                          {formatTimestamp(log.timestampUtc)}
                        </td>
                        <td>
                          <Badge tone={severityTone(log.severity)}>{log.severity}</Badge>
                        </td>
                        <td className="font-mono text-[11px] text-ink-secondary max-w-[210px] truncate" title={log.category}>
                          {log.category}
                        </td>
                        <td className="font-mono text-xs text-ink-primary max-w-[460px] break-words">
                          {log.message}
                        </td>
                        <td className="text-end" onClick={(e) => e.stopPropagation()}>
                          {log.traceId ? (
                            <button
                              type="button"
                              onClick={() => onInspectTrace(log.traceId!)}
                              className="rounded-md bg-brand-soft px-2 py-0.5 font-mono text-[11px] font-medium text-brand hover:underline whitespace-nowrap"
                              title={log.traceId}
                            >
                              {log.traceId.slice(0, 10)}
                            </button>
                          ) : (
                            <span className="text-ink-muted">—</span>
                          )}
                        </td>
                      </tr>
                      {isExpanded && (
                        <tr className="bg-surface-2/50 hover:bg-surface-2/50">
                          <td colSpan={6} className="p-4 space-y-3">
                            <div className="flex flex-wrap gap-4 text-[11px] text-ink-secondary font-mono">
                              <span>{t('LabelService')}: <strong className="text-ink-primary">{log.serviceName || '—'}</strong></span>
                              <span>{t('LabelEnvironment')}: <strong className="text-ink-primary">{log.environment || '—'}</strong></span>
                              <span>{t('ColEndpoint')}: <strong className="text-ink-primary">{log.endpoint || '—'}</strong></span>
                              <span>Span: <strong className="text-ink-primary">{log.spanId || '—'}</strong></span>
                            </div>
                            {log.properties && Object.keys(log.properties).length > 0 && (
                              <pre className="rounded-lg border border-borderc-subtle bg-surface-2 dark:bg-surface-0 p-3 font-mono text-[11px] text-sky-900 dark:text-cyan-300 overflow-x-auto">
                                {JSON.stringify(log.properties, null, 2)}
                              </pre>
                            )}
                            {log.exception && (
                              <div className="rounded-lg border border-rose-500/35 bg-rose-500/[0.08] p-3 font-mono text-[11px] text-rose-800 dark:text-rose-200 space-y-1.5">
                                <div className="font-bold text-rose-700 dark:text-rose-400">
                                  {log.exception.type}: {log.exception.message}
                                </div>
                                {log.exception.stackTrace && (
                                  <pre className="max-h-52 overflow-auto rounded border border-rose-200 dark:border-rose-500/20 bg-rose-50 dark:bg-surface-0/90 p-2.5 whitespace-pre text-[10px] text-rose-900 dark:text-rose-200">
                                    {log.exception.stackTrace}
                                  </pre>
                                )}
                              </div>
                            )}
                          </td>
                        </tr>
                      )}
                    </React.Fragment>
                  );
                })
              ) : error ? (
                <tr>
                  <td colSpan={6}>
                    <ErrorState error={error} onRetry={() => setRetrySeq((n) => n + 1)} compact />
                  </td>
                </tr>
              ) : loading && !liveMode ? (
                <tr>
                  <td colSpan={6}>
                    <LoadingState compact />
                  </td>
                </tr>
              ) : (
                <tr>
                  <td colSpan={6}>
                    <EmptyState icon={<FileText className="h-5 w-5" />} title={t('NoLogsFound')} />
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>

        {!liveMode && data && data.totalCount > 0 && (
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
                options={[25, 50, 100].map((s) => ({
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
    </div>
  );
};
