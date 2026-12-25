import React, { useEffect, useMemo, useRef, useState } from 'react';
import { AlertCircle, ChevronDown, ChevronRight, FileText, GitBranch, ListTree, RotateCcw, SearchX } from 'lucide-react';
import type { CallTreeNode, LogRecord, NavViewId, TraceDetail, TraceSnapshot } from '../types';
import { ApiError } from '../lib/api';
import { formatBytes, formatDuration, formatNumber, formatPercent, formatTimestamp } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import type { ViewParams } from '../lib/router';
import { getCategoryIcon, getCategoryLabel, getCategorySlot, getSystemName } from '../lib/telemetry';
import { useQuery } from '../lib/useQuery';
import { useChartPalette } from './EChart';
import { CopyButton, ExceptionBlock, SpanDetails } from './SpanDetails';
import { Badge, EmptyState, ErrorState, LoadingState, type Notify, Segmented, SeverityBadge, SlideOverDrawer, Tabs } from './UiPrimitives';

const ROW_BATCH = 200;
type InspectorTab = 'timeline' | 'logs' | 'code';

interface SpanRow {
  span: TraceSnapshot;
  depth: number;
  childCount: number;
}

const toTime = (value: string): number => new Date(value).getTime();
const isFailed = (span: TraceSnapshot): boolean => Boolean(span.exception) || (span.httpStatusCode ?? 0) >= 500 || [span.sqlDetails?.isSuccess, span.redisDetails?.isSuccess].includes(false) || Boolean(span.messagingDetails?.errorMessage);

/** Orders spans as a tree. Spans whose parent is missing, for example because it was sampled out, start a branch of their own. */
function buildRows(spans: TraceSnapshot[], collapsed: Set<string>): SpanRow[] {
  const ids = new Set(spans.map((s) => s.spanId));
  const children = new Map<string, TraceSnapshot[]>();
  for (const span of [...spans].sort((a, b) => toTime(a.startTimestampUtc) - toTime(b.startTimestampUtc))) {
    const parent = span.parentSpanId && span.parentSpanId !== span.spanId && ids.has(span.parentSpanId) ? span.parentSpanId : '';
    children.set(parent, [...(children.get(parent) ?? []), span]);
  }
  const rows: SpanRow[] = [];
  const visited = new Set<string>();
  const add = (span: TraceSnapshot, depth: number) => {
    if (visited.has(span.spanId)) return;
    visited.add(span.spanId);
    const next = children.get(span.spanId) ?? [];
    rows.push({ span, depth, childCount: next.length });
    if (!collapsed.has(span.spanId)) next.forEach((child) => add(child, depth + 1));
  };
  (children.get('') ?? []).forEach((span) => add(span, 0));
  return rows;
}

interface TraceInspectorProps {
  spanId: string;
  onClose: () => void;
  navigate: (view: NavViewId, params?: ViewParams) => void;
  notify: Notify;
}

export const TraceInspector: React.FC<TraceInspectorProps> = ({ spanId, onClose, navigate, notify }) => {
  const { t } = usePrefs();
  const { data, error, isLoading, isStale, reload } = useQuery<TraceDetail>(spanId ? `/api/traces/${encodeURIComponent(spanId)}` : null);
  const [tab, setTab] = useState<InspectorTab>('timeline');
  const [openSpan, setOpenSpan] = useState('');
  const detail = spanId && data && !isStale ? data : null;

  useEffect(() => setTab('timeline'), [spanId]);
  useEffect(() => setOpenSpan(detail?.spanId ?? ''), [detail]);

  const spans = useMemo(() => (detail ? (detail.spans.length > 0 ? detail.spans : [detail as TraceSnapshot]) : []), [detail]);
  const profiled = spans.filter((s) => (s.callTree?.children?.length ?? 0) > 0);
  const isMissing = error instanceof ApiError && error.kind === 'notFound';
  const services = new Set(spans.map((s) => s.serviceName).filter(Boolean)).size;

  return (
    <SlideOverDrawer
      open={spanId !== ''}
      onClose={onClose}
      size="xl"
      icon={<GitBranch className="h-4 w-4" />}
      title={<span className="font-mono">{detail?.operationName ?? t('TraceDetails')}</span>}
      subtitle={
        detail && (
          <span className="flex flex-wrap items-center gap-x-3 gap-y-1">
            {detail.httpStatusCode ? <Badge tone={detail.hasError ? 'error' : detail.httpStatusCode >= 400 ? 'warn' : 'ok'}>{detail.httpStatusCode}</Badge> : detail.hasError && <Badge tone="error">{t('StatusErr')}</Badge>}
            <span>{formatTimestamp(detail.startTimestampUtc)}</span>
            <strong className="font-semibold text-ink-primary">{formatDuration(detail.durationMs)}</strong>
            <span>{t('TraceSummary', { spans: formatNumber(detail.totalSpanCount), services: formatNumber(services) })}</span>
            <span className="flex min-w-0 items-center gap-0.5">
              <span className="truncate font-mono">{detail.traceId}</span>
              <CopyButton value={detail.traceId} notify={notify} label={t('CopyTraceId')} />
            </span>
          </span>
        )
      }
      tabs={
        detail && (
          <Tabs<InspectorTab>
            value={tab}
            onChange={setTab}
            items={[
              { id: 'timeline', label: t('TabTimeline'), count: detail.totalSpanCount, icon: <GitBranch className="h-3.5 w-3.5" /> },
              { id: 'logs', label: t('Logs'), count: detail.correlatedLogs.length, icon: <FileText className="h-3.5 w-3.5" /> },
              ...(profiled.length > 0 ? [{ id: 'code' as const, label: t('TabCallTree'), icon: <ListTree className="h-3.5 w-3.5" /> }] : []),
            ]}
          />
        )
      }
      bodyClassName="p-4"
    >
      {!detail && error !== null && (isMissing ? <EmptyState icon={<SearchX className="h-5 w-5" />} title={t('TraceNotFoundTitle')} subtitle={t('TraceNotFoundDesc')} /> : <ErrorState error={error} onRetry={reload} />)}
      {!detail && error === null && (isLoading || isStale) && <LoadingState />}
      {detail && tab === 'timeline' && <Timeline key={detail.traceId} spans={spans} total={detail.totalSpanCount} openSpan={openSpan} onOpen={setOpenSpan} notify={notify} />}
      {detail && tab === 'logs' && <TraceLogs logs={detail.correlatedLogs} notify={notify} onShowAll={() => navigate('logs', { traceId: detail.traceId })} />}
      {detail && tab === 'code' && <CallTree spans={profiled} />}
    </SlideOverDrawer>
  );
};

const Timeline: React.FC<{ spans: TraceSnapshot[]; total: number; openSpan: string; onOpen: (id: string) => void; notify: Notify }> = ({ spans, total, openSpan, onOpen, notify }) => {
  const { t } = usePrefs();
  const [collapsed, setCollapsed] = useState<Set<string>>(new Set());
  const [limit, setLimit] = useState(ROW_BATCH);
  const rows = useMemo(() => buildRows(spans, collapsed), [spans, collapsed]);
  const start = Math.min(...spans.map((s) => toTime(s.startTimestampUtc)));
  const duration = Math.max(0.01, ...spans.map((s) => toTime(s.startTimestampUtc) - start + s.durationMs));
  const opened = useRef<HTMLDivElement | null>(null);

  // The selected span can be far down in a large trace.
  const openIndex = rows.findIndex((r) => r.span.spanId === openSpan);
  useEffect(() => {
    if (openIndex >= limit) setLimit(openIndex + ROW_BATCH);
    else if (openIndex > 8) opened.current?.scrollIntoView({ block: 'center' });
  }, [openSpan === '' ? '' : spans]);

  const toggle = (id: string) =>
    setCollapsed((current) => {
      const next = new Set(current);
      if (!next.delete(id)) next.add(id);
      return next;
    });

  return (
    <div className="rl-panel overflow-x-auto">
      <div className="min-w-[640px]">
        <div className="flex border-b border-borderc-subtle bg-surface-2/60 text-2xs text-ink-muted">
          <div className="w-[42%] shrink-0 px-3 py-2 font-semibold">{t('ColOperation')}</div>
          <div className="relative me-20 h-8 flex-1" dir="ltr">
            {[0, 0.25, 0.5, 0.75, 1].map((position) => (
              <span key={position} className="absolute top-2 whitespace-nowrap tabular-nums" style={{ left: `${position * 100}%`, transform: `translateX(${position === 0 ? 0 : position === 1 ? -100 : -50}%)` }}>
                {formatDuration(duration * position)}
              </span>
            ))}
          </div>
        </div>
        {rows.slice(0, limit).map((row) => (
          <div key={row.span.spanId} ref={row.span.spanId === openSpan ? opened : undefined} className="border-b border-borderc-subtle last:border-b-0">
            <TimelineRow row={row} start={start} duration={duration} isOpen={row.span.spanId === openSpan} isCollapsed={collapsed.has(row.span.spanId)} onOpen={() => onOpen(row.span.spanId === openSpan ? '' : row.span.spanId)} onToggle={() => toggle(row.span.spanId)} />
            {row.span.spanId === openSpan && (
              <div className="border-t border-borderc-subtle bg-surface-0/60 p-4">
                <SpanDetails span={row.span} notify={notify} />
              </div>
            )}
          </div>
        ))}
        {rows.length > limit && (
          <button type="button" onClick={() => setLimit((n) => n + ROW_BATCH)} className="w-full py-2.5 text-xs font-medium text-brand hover:bg-surface-2">
            {t('ShowMore', { count: formatNumber(rows.length - limit) })}
          </button>
        )}
      </div>
      {total > spans.length && <div className="border-t border-borderc-subtle px-3 py-2 text-2xs text-ink-muted">{t('SpansTruncated', { shown: formatNumber(spans.length), total: formatNumber(total) })}</div>}
    </div>
  );
};

const TimelineRow: React.FC<{ row: SpanRow; start: number; duration: number; isOpen: boolean; isCollapsed: boolean; onOpen: () => void; onToggle: () => void }> = ({ row: { span, depth, childCount }, start, duration, isOpen, isCollapsed, onOpen, onToggle }) => {
  const { t, dir } = usePrefs();
  const palette = useChartPalette();
  const failed = isFailed(span);
  const color = failed ? palette.crit : palette.series[getCategorySlot(span.category)];
  const Icon = getCategoryIcon(span.category);
  const left = Math.min(99.5, ((toTime(span.startTimestampUtc) - start) / duration) * 100);
  const width = Math.max(0.5, Math.min(100 - left, (span.durationMs / duration) * 100));
  const Toggle = isCollapsed ? (dir === 'rtl' ? ChevronDown : ChevronRight) : ChevronDown;
  const caption = [span.serviceName, span.dependency ? getSystemName(span.dependency.system) : getCategoryLabel(span.category, t)].filter(Boolean).join(' · ');

  return (
    <div className={`flex items-center text-xs transition-colors ${isOpen ? 'bg-brand-soft' : 'hover:bg-surface-2/60'}`}>
      <div className="flex w-[42%] shrink-0 items-center gap-1.5 py-1.5 pe-2" style={{ paddingInlineStart: 8 + Math.min(depth, 12) * 14 }}>
        <button type="button" onClick={onToggle} disabled={childCount === 0} aria-expanded={childCount > 0 ? !isCollapsed : undefined} aria-label={t('ToggleChildren')} className="flex h-5 w-5 shrink-0 items-center justify-center rounded text-ink-muted hover:bg-surface-3 disabled:invisible">
          <Toggle className="h-3.5 w-3.5" />
        </button>
        <button type="button" onClick={onOpen} aria-expanded={isOpen} className="flex min-w-0 flex-1 items-center gap-2 text-start">
          {failed ? <AlertCircle className="h-3.5 w-3.5 shrink-0 text-crit-ink" /> : <Icon className="h-3.5 w-3.5 shrink-0" style={{ color }} aria-hidden />}
          <span className="min-w-0">
            <span className="block truncate font-mono text-2xs font-medium text-ink-primary" title={span.operationName}>
              {span.operationName}
            </span>
            <span className="block truncate text-[0.625rem] text-ink-muted">{caption}</span>
          </span>
        </button>
      </div>
      <button type="button" tabIndex={-1} onClick={onOpen} aria-hidden className="relative me-20 h-9 flex-1" dir="ltr">
        <span className="absolute top-1/2 h-3 -translate-y-1/2 rounded-[3px]" style={{ left: `${left}%`, width: `${width}%`, minWidth: 3, backgroundColor: color }} />
        <span className="absolute top-1/2 -translate-y-1/2 ps-1.5 text-2xs whitespace-nowrap text-ink-secondary tabular-nums" style={{ left: `${left + width}%` }}>
          {formatDuration(span.durationMs)}
        </span>
      </button>
    </div>
  );
};

const TraceLogs: React.FC<{ logs: LogRecord[]; notify: Notify; onShowAll: () => void }> = ({ logs, notify, onShowAll }) => {
  const { t } = usePrefs();
  if (logs.length === 0) return <EmptyState icon={<FileText className="h-5 w-5" />} title={t('NoLogs')} />;
  return (
    <div className="space-y-3">
      <div className="rl-panel divide-y divide-borderc-subtle">
        {logs.map((log) => (
          <div key={log.id} className="space-y-2 px-3.5 py-2.5">
            <div className="flex flex-wrap items-center gap-2 text-2xs text-ink-muted">
              <SeverityBadge severity={log.severity} />
              <span className="tabular-nums">{formatTimestamp(log.timestampUtc)}</span>
              <span className="min-w-0 truncate font-mono">{log.category}</span>
            </div>
            <div className="text-xs break-words whitespace-pre-wrap text-ink-primary">{log.message}</div>
            {log.exception && <ExceptionBlock exception={log.exception} notify={notify} />}
          </div>
        ))}
      </div>
      <button type="button" className="rl-btn" onClick={onShowAll}>
        <FileText className="h-3.5 w-3.5" />
        {t('OpenInLogs')}
      </button>
    </div>
  );
};

const CallTree: React.FC<{ spans: TraceSnapshot[] }> = ({ spans }) => {
  const { t } = usePrefs();
  const [mode, setMode] = useState<'tree' | 'flame'>('tree');
  const roots = spans.map((s) => s.callTree).filter((c): c is CallTreeNode => Boolean(c));
  return (
    <div className="space-y-3">
      <Segmented
        label={t('TabCallTree')}
        value={mode}
        onChange={setMode}
        items={[
          { id: 'tree', label: t('CallTree') },
          { id: 'flame', label: t('FlameGraph') },
        ]}
      />
      {roots.map((root) => (
        <div key={root.id} className="rl-panel overflow-x-auto">
          {mode === 'tree' ? (
            <div className="min-w-[560px] divide-y divide-borderc-subtle">
              <CallTreeRow node={root} total={Math.max(0.01, root.durationMs)} depth={0} />
            </div>
          ) : (
            <FlameGraph root={root} />
          )}
        </div>
      ))}
    </div>
  );
};

const getSelfTime = (node: CallTreeNode): number => Math.max(0, node.durationMs - node.children.reduce((sum, c) => sum + c.durationMs, 0));

const CallTreeRow: React.FC<{ node: CallTreeNode; total: number; depth: number }> = ({ node, total, depth }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const [isOpen, setIsOpen] = useState(true);
  const share = Math.min(100, (node.durationMs / total) * 100);
  const Toggle = isOpen ? ChevronDown : ChevronRight;
  return (
    <>
      <div className="flex items-center gap-3 py-2 pe-3.5 text-xs hover:bg-surface-2/60" style={{ paddingInlineStart: 8 + Math.min(depth, 16) * 16 }}>
        <button type="button" onClick={() => setIsOpen((o) => !o)} disabled={node.children.length === 0} aria-expanded={isOpen} aria-label={t('ToggleChildren')} className="flex h-5 w-5 shrink-0 items-center justify-center rounded text-ink-muted hover:bg-surface-3 disabled:invisible">
          <Toggle className={`h-3.5 w-3.5 ${isOpen ? '' : 'rtl:rotate-180'}`} />
        </button>
        <span className="min-w-0 flex-1">
          <span className="block truncate font-mono text-2xs font-medium" title={node.operationName}>
            {node.operationName}
          </span>
          <span className="block text-[0.625rem] text-ink-muted">{getCategoryLabel(node.component, t)}</span>
        </span>
        <span className="hidden w-24 items-center sm:flex">
          <span className="h-1.5 rounded-full" style={{ width: `${Math.max(2, share)}%`, backgroundColor: palette.series[getCategorySlot(node.component)] }} />
        </span>
        <span className="w-12 text-end text-2xs text-ink-muted tabular-nums">{formatPercent(share, 0)}</span>
        <span className="w-20 text-end font-semibold tabular-nums">{formatDuration(node.durationMs)}</span>
        <span className="hidden w-28 text-end text-2xs text-ink-muted tabular-nums md:block">
          {t('SelfTime')} {formatDuration(getSelfTime(node))}
        </span>
        <span className="hidden w-20 text-end text-2xs text-ink-muted tabular-nums md:block">{formatBytes(node.memoryAllocatedBytes)}</span>
      </div>
      {isOpen && node.children.map((child, index) => <CallTreeRow key={child.id || index} node={child} total={total} depth={depth + 1} />)}
    </>
  );
};

interface Frame {
  node: CallTreeNode;
  depth: number;
  start: number;
}

const FlameGraph: React.FC<{ root: CallTreeNode }> = ({ root }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const [zoom, setZoom] = useState<Frame | null>(null);
  const [hovered, setHovered] = useState<Frame | null>(null);
  const frames = useMemo(() => {
    const result: Frame[] = [];
    const base = toTime(root.startTimestampUtc);
    const add = (node: CallTreeNode, depth: number) => {
      result.push({ node, depth, start: Math.max(0, toTime(node.startTimestampUtc) - base) });
      node.children.forEach((child) => add(child, depth + 1));
    };
    add(root, 0);
    return result;
  }, [root]);

  const from = zoom?.start ?? 0;
  const span = Math.max(0.01, zoom?.node.durationMs ?? root.durationMs);
  const depth = Math.max(...frames.map((f) => f.depth)) + 1;
  return (
    <div className="space-y-3 p-3.5">
      <div className="flex min-h-7 flex-wrap items-center justify-between gap-2 text-xs text-ink-secondary">
        <span className="min-w-0 truncate">
          {hovered ? (
            <>
              <strong className="font-mono text-ink-primary">{hovered.node.operationName}</strong> · {formatDuration(hovered.node.durationMs)} · {t('SelfTime')} {formatDuration(getSelfTime(hovered.node))}
            </>
          ) : (
            t('FlameHint')
          )}
        </span>
        <button type="button" className={`rl-btn h-7 ${zoom ? '' : 'invisible'}`} onClick={() => setZoom(null)}>
          <RotateCcw className="h-3 w-3" />
          {t('ResetZoom')}
        </button>
      </div>
      <div className="relative min-w-[480px] overflow-hidden" dir="ltr" style={{ height: depth * 26 }}>
        {frames.map((frame, index) => {
          const left = ((frame.start - from) / span) * 100;
          const right = ((frame.start + frame.node.durationMs - from) / span) * 100;
          if (right <= 0 || left >= 100) return null;
          const clamped = Math.max(0, left);
          return (
            <button
              key={frame.node.id || index}
              type="button"
              onClick={() => setZoom(frame.depth === 0 ? null : frame)}
              onMouseEnter={() => setHovered(frame)}
              onMouseLeave={() => setHovered(null)}
              title={`${frame.node.operationName} · ${formatDuration(frame.node.durationMs)}`}
              className="absolute h-6 truncate rounded-[3px] border border-surface-1 px-1.5 text-start font-mono text-2xs text-ink-primary hover:brightness-110"
              style={{ top: frame.depth * 26, left: `${clamped}%`, width: `max(3px, ${Math.min(100, right) - clamped}%)`, backgroundColor: `color-mix(in srgb, ${palette.series[getCategorySlot(frame.node.component)]} 38%, var(--bg-1))` }}
            >
              {frame.node.operationName}
            </button>
          );
        })}
      </div>
    </div>
  );
};
