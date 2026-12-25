import React, { useEffect, useMemo, useRef, useState } from 'react';
import { AlertCircle, ChevronDown, Download, FileText, GitBranch, Pause, Radio } from 'lucide-react';
import type { GlobalFilterState, LogRecord, PagedResult } from '../types';
import { CodeBlock, ExceptionBlock } from '../components/SpanDetails';
import { EmptyState, ErrorState, Fact, FilterChip, LoadingState, Pagination, RemovableChip, SearchInput, SeverityBadge } from '../components/UiPrimitives';
import { apiUrl } from '../lib/api';
import { hasRolePermission } from '../lib/config';
import { connection } from '../lib/connection';
import { formatNumber, formatTimestamp, includesText, splitTimestamp, text } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { getSeverityLabel, normalizeSeverity, SEVERITIES } from '../lib/telemetry';
import { globalFilterParams } from '../lib/timeRange';
import { useDebounced, useQuery } from '../lib/useQuery';
import type { ViewProps } from './viewProps';

const MAX_LIVE_LOGS = 500;
const LIVE_FLUSH_MS = 250;
const STREAM_RETRY_MS = 3000;

const ACCENTS: Record<string, string> = {
  Critical: 'border-s-crit',
  Error: 'border-s-crit',
  Warning: 'border-s-warn',
  Information: 'border-s-brand',
};

/** Follows the log stream. New entries are collected and shown together, so a burst does not block the page. */
function useLogStream(isEnabled: boolean) {
  const [logs, setLogs] = useState<LogRecord[]>([]);
  const [isOpen, setIsOpen] = useState(false);

  useEffect(() => {
    if (!isEnabled) return;
    let source: EventSource | null = null;
    let retry: ReturnType<typeof setTimeout> | undefined;
    let buffer: LogRecord[] = [];

    const close = () => {
      clearTimeout(retry);
      source?.close();
      source = null;
      setIsOpen(false);
    };
    const open = () => {
      close();
      if (document.visibilityState === 'hidden') return;
      const current = new EventSource(apiUrl('/api/logs/stream'), { withCredentials: true });
      source = current;
      const onAlive = () => {
        setIsOpen(true);
        connection.reportContact();
      };
      current.addEventListener('ready', onAlive);
      current.addEventListener('ping', onAlive);
      current.onmessage = (event: MessageEvent<string>) => {
        try {
          buffer.push(JSON.parse(event.data) as LogRecord);
        } catch {
          // A damaged entry must not end the stream.
        }
      };
      current.onerror = () => {
        setIsOpen(false);
        connection.reportFailure();
        // The browser reconnects after a lost connection, but gives up after an error response.
        if (current.readyState === EventSource.CLOSED) retry = setTimeout(open, STREAM_RETRY_MS);
      };
    };
    const onVisibilityChange = () => (document.visibilityState === 'hidden' ? close() : open());

    const flush = setInterval(() => {
      if (buffer.length === 0) return;
      const added = buffer.slice(-MAX_LIVE_LOGS).reverse();
      buffer = [];
      setLogs((previous) => [...added, ...previous].slice(0, MAX_LIVE_LOGS));
    }, LIVE_FLUSH_MS);
    document.addEventListener('visibilitychange', onVisibilityChange);
    open();
    return () => {
      clearInterval(flush);
      document.removeEventListener('visibilitychange', onVisibilityChange);
      close();
    };
  }, [isEnabled]);

  return { logs, setLogs, isOpen };
}

const isSame = (value: unknown, filter: string): boolean => !filter || text(value).toLowerCase() === filter.toLowerCase();
const isErrorLog = (log: LogRecord): boolean => Boolean(log.exception) || ['Error', 'Critical'].includes(normalizeSeverity(log.severity));

function matchesLive(log: LogRecord, filters: GlobalFilterState, params: Record<string, string>): boolean {
  return (
    isSame(log.serviceName, filters.service) &&
    isSame(log.environment, filters.env) &&
    isSame(log.instanceId, filters.instance) &&
    isSame(log.traceId, params.traceId ?? '') &&
    (!params.severity || normalizeSeverity(log.severity) === params.severity) &&
    (params.onlyErrors !== 'true' || isErrorLog(log)) &&
    (!params.query || [log.message, log.category, log.traceId, log.endpoint, log.exception?.type, log.exception?.message].some((part) => includesText(part, params.query)))
  );
}

export const LogsView: React.FC<ViewProps> = ({ filters, refreshKey, params, setParams, inspect, notify }) => {
  const { t } = usePrefs();
  const [search, setSearch] = useState(params.query ?? '');
  const query = useDebounced(search.trim());
  const [isLive, setIsLive] = useState(false);
  const [expanded, setExpanded] = useState('');
  const stream = useLogStream(isLive);

  const change = (next: Record<string, string>) => setParams({ page: '', ...next });
  useEffect(() => {
    if (query !== (params.query ?? '')) change({ query });
  }, [query]);
  useEffect(() => {
    if ((params.query ?? '') !== query) setSearch(params.query ?? '');
  }, [params.query]);

  const page = Number(params.page) || 1;
  const pageSize = Number(params.pageSize) || 50;
  const onlyErrors = params.onlyErrors === 'true';
  const criteria = { ...globalFilterParams(filters), query: params.query, severity: params.severity, traceId: params.traceId, onlyErrors: onlyErrors || undefined };
  const result = useQuery<PagedResult<LogRecord>>(isLive ? null : '/api/logs', { ...criteria, page, pageSize }, refreshKey);

  const liveRows = useMemo(() => stream.logs.filter((log) => matchesLive(log, filters, params)), [stream.logs, filters, params]);
  const rows = isLive ? liveRows : (result.data?.items ?? []);
  const lastRows = useRef<LogRecord[]>([]);
  lastRows.current = rows;

  const toggleLive = () => {
    // The stream continues where the list ends.
    if (!isLive) stream.setLogs(page === 1 ? lastRows.current.slice(0, 100) : []);
    setIsLive((on) => !on);
  };

  const hasFilters = Boolean(params.query || params.severity || params.traceId || onlyErrors);
  const resetFilters = () => {
    setSearch('');
    change({ query: '', severity: '', traceId: '', onlyErrors: '' });
  };

  return (
    <section className="rl-panel flex flex-col overflow-hidden">
      <div className="space-y-2.5 border-b border-borderc-subtle p-3.5">
        <div className="flex flex-wrap items-center gap-2">
          <SearchInput value={search} onChange={setSearch} placeholder={t('LogSearchPlaceholder')} className="min-w-56 flex-1" />
          <button type="button" aria-pressed={onlyErrors} onClick={() => change({ onlyErrors: onlyErrors ? '' : 'true', severity: '' })} className={`rl-btn ${onlyErrors ? 'rl-chip-active' : ''}`}>
            <AlertCircle className="h-3.5 w-3.5" />
            {t('OnlyErrors')}
          </button>
          <button type="button" aria-pressed={isLive} onClick={toggleLive} className={`rl-btn min-w-32 ${isLive ? 'border-ok/40 bg-ok/10 text-ok-ink' : ''}`}>
            {isLive ? <Pause className="h-3.5 w-3.5" /> : <Radio className="h-3.5 w-3.5" />}
            {t(isLive ? 'PauseStream' : 'LiveStream')}
          </button>
          {hasRolePermission('Operator') &&
            (['json', 'csv'] as const).map((format) => (
              <a key={format} href={apiUrl(`/api/logs/export/${format}`, criteria)} className="rl-btn" download title={t(format === 'json' ? 'ExportJson' : 'ExportCsv')}>
                <Download className="h-3.5 w-3.5" />
                {format.toUpperCase()}
              </a>
            ))}
        </div>
        <div className="flex flex-wrap items-center gap-1.5">
          <FilterChip active={!params.severity} onClick={() => change({ severity: '' })}>
            {t('AllSeverities')}
          </FilterChip>
          {SEVERITIES.map((severity) => (
            <FilterChip key={severity} active={params.severity === severity} onClick={() => change({ severity: params.severity === severity ? '' : severity, onlyErrors: '' })}>
              {getSeverityLabel(severity, t)}
            </FilterChip>
          ))}
          {params.traceId && <RemovableChip label={t('ColTraceId')} value={params.traceId} onRemove={() => change({ traceId: '' })} />}
          {isLive && (
            <span role="status" className={`ms-auto inline-flex items-center gap-1.5 text-2xs font-medium ${stream.isOpen ? 'text-ok-ink' : 'text-warn-ink'}`}>
              <span className={`h-2 w-2 rounded-full ${stream.isOpen ? 'bg-ok' : 'bg-warn'} rl-live-dot`} />
              {stream.isOpen ? t('LiveCount', { count: formatNumber(liveRows.length) }) : t('Connecting')}
            </span>
          )}
        </div>
      </div>

      <div className={`overflow-x-auto transition-opacity ${result.isStale && !isLive ? 'opacity-50' : ''}`}>
        <table className="rl-table">
          <thead>
            <tr>
              <th>{t('ColDate')}</th>
              <th className="max-sm:hidden">{t('ColSeverity')}</th>
              <th>{t('ColMessage')}</th>
              <th className="max-sm:hidden">{t('LabelService')}</th>
              <th className="w-20">
                <span className="sr-only">{t('ViewTrace')}</span>
              </th>
            </tr>
          </thead>
          <tbody>
            {rows.map((log) => (
              <LogRow key={log.id} log={log} isExpanded={expanded === log.id} onToggle={() => setExpanded((id) => (id === log.id ? '' : log.id))} inspect={inspect} notify={notify} onFilterTrace={() => change({ traceId: text(log.traceId) })} />
            ))}
          </tbody>
        </table>
        {rows.length === 0 &&
          (isLive ? (
            <EmptyState icon={<Radio className="h-5 w-5" />} title={t('WaitingForLogs')} subtitle={t('WaitingForLogsHint')} />
          ) : result.error ? (
            <ErrorState error={result.error} onRetry={result.reload} compact />
          ) : result.isLoading ? (
            <LoadingState compact />
          ) : (
            <EmptyState
              icon={<FileText className="h-5 w-5" />}
              title={t('NoLogsFound')}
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
      {!isLive && result.data && <Pagination {...result.data} onChange={(p, size) => setParams({ page: p > 1 ? String(p) : '', pageSize: size === 50 ? '' : String(size) })} />}
    </section>
  );
};

const LogRow: React.FC<{ log: LogRecord; isExpanded: boolean; onToggle: () => void; onFilterTrace: () => void } & Pick<ViewProps, 'inspect' | 'notify'>> = ({ log, isExpanded, onToggle, onFilterTrace, inspect, notify }) => {
  const { t } = usePrefs();
  const accent = ACCENTS[normalizeSeverity(log.severity)] ?? 'border-s-borderc-strong';
  const properties = Object.entries(log.properties ?? {});
  const [date, time] = splitTimestamp(log.timestampUtc);
  return (
    <>
      <tr className="cursor-pointer" onClick={onToggle}>
        <td className={`border-s-2 align-top whitespace-nowrap text-ink-muted tabular-nums ${accent}`}>
          <span className="max-sm:hidden">{date} </span>
          {time}
        </td>
        <td className="align-top max-sm:hidden">
          <SeverityBadge severity={log.severity} />
        </td>
        <td className="w-full max-w-0 min-w-40 align-top sm:min-w-72 5xl:w-3/4">
          <button type="button" aria-expanded={isExpanded} className="flex w-full items-start gap-1.5 text-start">
            <ChevronDown className={`mt-0.5 h-3.5 w-3.5 shrink-0 text-ink-muted transition-transform ${isExpanded ? '' : '-rotate-90 rtl:rotate-90'}`} aria-hidden />
            <span className="min-w-0 flex-1">
              <span className={`block break-words ${isExpanded ? 'whitespace-pre-wrap' : 'line-clamp-2'}`}>{log.message}</span>
              <span className="mt-0.5 block truncate font-mono text-2xs text-ink-muted" title={log.category}>
                <span className="font-sans font-medium text-ink-secondary sm:hidden">
                  {getSeverityLabel(log.severity, t)} · {log.serviceName} ·{' '}
                </span>
                {log.category}
              </span>
            </span>
          </button>
        </td>
        <td className="max-w-40 truncate align-top text-ink-secondary max-sm:hidden" title={log.serviceName}>
          {log.serviceName || '—'}
        </td>
        <td className="text-end align-top" onClick={(event) => event.stopPropagation()}>
          {log.traceId && (
            <button type="button" onClick={() => inspect(text(log.traceId))} title={`${t('ViewTrace')} · ${log.traceId}`} aria-label={t('ViewTrace')} className="rl-btn h-7 w-7 px-0 text-brand">
              <GitBranch className="h-3.5 w-3.5" />
            </button>
          )}
        </td>
      </tr>
      {isExpanded && (
        <tr className="bg-surface-2/40 hover:bg-surface-2/40!">
          <td colSpan={5} className="space-y-4 p-4!">
            <dl className="grid grid-cols-2 gap-x-4 gap-y-3 sm:grid-cols-3 lg:grid-cols-5">
              <Fact label={t('LabelEnvironment')}>{log.environment}</Fact>
              <Fact label={t('LabelInstance')} mono>
                {log.instanceId}
              </Fact>
              <Fact label={t('ColEndpoint')} mono>
                {log.endpoint}
              </Fact>
              <Fact label={t('CorrelationId')} mono>
                {log.correlationId}
              </Fact>
              <Fact label={t('ColTraceId')} mono>
                {log.traceId && (
                  <button type="button" onClick={onFilterTrace} title={t('FilterLogsByTrace')} className="text-start break-all text-brand hover:underline">
                    {log.traceId}
                  </button>
                )}
              </Fact>
            </dl>
            {properties.length > 0 && <CodeBlock title={t('Properties')} code={JSON.stringify(log.properties, null, 2)} notify={notify} />}
            {log.exception && <ExceptionBlock exception={log.exception} notify={notify} />}
          </td>
        </tr>
      )}
    </>
  );
};
