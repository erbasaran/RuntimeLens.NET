import React, { useEffect, useMemo, useState } from 'react';
import {
  AlertTriangle,
  ChevronDown,
  ChevronRight,
  Clock,
  Copy,
  Database,
  Flame,
  GitBranch,
  Globe,
  HardDrive,
  Layers,
  ListTree,
  RotateCcw,
  Server,
  Tag,
  X,
} from 'lucide-react';
import type { CallTreeNode, TraceDetail } from '../types';
import {
  apiGet,
  copyToClipboard,
  formatBytes,
  formatDuration,
  formatTimestamp,
} from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { Badge, categoryTone, ErrorState, LoadingState, SearchInput, severityTone } from './UiPrimitives';

interface TraceInspectorModalProps {
  traceId: string | null;
  onClose: () => void;
  onNotify: (msg: string, tone?: 'ok' | 'error' | 'info') => void;
}

type InspectorTab = 'summary' | 'waterfall' | 'calltree' | 'flamegraph' | 'tags' | 'logs';

interface FlameFrame {
  id: string;
  name: string;
  component: string;
  depth: number;
  startMs: number;
  durationMs: number;
  selfMs: number;
  memoryBytes: number;
}

function flattenCallTree(
  node: CallTreeNode,
  rootStartMs: number,
  depth = 0,
  out: FlameFrame[] = []
): FlameFrame[] {
  const startMs = Math.max(0, new Date(node.startTimestampUtc).getTime() - rootStartMs);
  const childrenDur = (node.children ?? []).reduce((sum, c) => sum + (c.durationMs || 0), 0);
  const selfMs = Math.max(0, (node.durationMs || 0) - childrenDur);
  out.push({
    id: node.id || `${depth}-${out.length}`,
    name: node.operationName || 'Span',
    component: node.component || 'Custom',
    depth,
    startMs,
    durationMs: Math.max(0.05, node.durationMs || 0),
    selfMs,
    memoryBytes: node.memoryAllocatedBytes || 0,
  });
  for (const child of node.children ?? []) {
    flattenCallTree(child, rootStartMs, depth + 1, out);
  }
  return out;
}

function categoryBarColor(cat: string): string {
  const c = (cat || '').toLowerCase();
  if (c === 'http' || c === 'httpclient') return 'bg-blue-500';
  if (c === 'sql' || c === 'database') return 'bg-violet-500';
  if (c === 'redis' || c === 'cache') return 'bg-rose-500';
  if (c === 'method' || c === 'business') return 'bg-cyan-500';
  return 'bg-emerald-500';
}

const CallTreeRow: React.FC<{ node: CallTreeNode; rootDuration: number; depth?: number }> = ({
  node,
  rootDuration,
  depth = 0,
}) => {
  const [open, setOpen] = useState(true);
  const hasChildren = (node.children?.length ?? 0) > 0;
  const childrenDur = (node.children ?? []).reduce((s, c) => s + (c.durationMs || 0), 0);
  const selfMs = Math.max(0, (node.durationMs || 0) - childrenDur);
  const pct = rootDuration > 0 ? Math.min(100, (node.durationMs / rootDuration) * 100) : 100;

  return (
    <div>
      <div
        className="flex items-center gap-2 border-b border-borderc-subtle py-2 px-3 hover:bg-surface-2/70 text-xs transition-colors"
        style={{ paddingInlineStart: `${depth * 20 + 12}px` }}
      >
        <button
          type="button"
          onClick={() => setOpen((o) => !o)}
          className={`flex h-5 w-5 shrink-0 items-center justify-center rounded hover:bg-surface-3 ${hasChildren ? 'text-ink-secondary' : 'invisible'
            }`}
        >
          {open ? <ChevronDown className="h-3.5 w-3.5" /> : <ChevronRight className="h-3.5 w-3.5" />}
        </button>
        <Badge tone={categoryTone(node.component)}>{node.component || 'Span'}</Badge>
        <span className="font-mono font-medium text-ink-primary truncate flex-1">{node.operationName}</span>
        <div className="hidden sm:flex items-center gap-2 w-32 shrink-0">
          <div className="h-1.5 flex-1 rounded-full bg-surface-3 overflow-hidden">
            <div className={`h-full rounded-full ${categoryBarColor(node.component)}`} style={{ width: `${Math.max(3, pct)}%` }} />
          </div>
          <span className="w-10 text-end font-mono text-[10px] text-ink-muted tabular-nums">
            {pct.toFixed(0)}%
          </span>
        </div>
        <span className="w-20 text-end font-mono text-[11px] font-semibold text-ink-primary tabular-nums">
          {formatDuration(node.durationMs)}
        </span>
        <span className="hidden md:inline-block w-20 text-end font-mono text-[10px] text-ink-muted tabular-nums">
          self {formatDuration(selfMs)}
        </span>
        <span className="hidden lg:inline-block w-20 text-end font-mono text-[10px] text-ink-muted tabular-nums">
          {formatBytes(node.memoryAllocatedBytes)}
        </span>
      </div>
      {open &&
        (node.children ?? []).map((child, idx) => (
          <CallTreeRow
            key={child.id || idx}
            node={child}
            rootDuration={rootDuration}
            depth={depth + 1}
          />
        ))}
    </div>
  );
};

export const TraceInspectorModal: React.FC<TraceInspectorModalProps> = ({
  traceId,
  onClose,
  onNotify,
}) => {
  const { t } = usePrefs();
  const [tab, setTab] = useState<InspectorTab>('summary');
  const [loading, setLoading] = useState(false);
  const [notFound, setNotFound] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [detail, setDetail] = useState<TraceDetail | null>(null);
  const [tagSearch, setTagSearch] = useState('');
  const [flameZoom, setFlameZoom] = useState<FlameFrame | null>(null);
  const [hoveredFrame, setHoveredFrame] = useState<FlameFrame | null>(null);

  useEffect(() => {
    if (!traceId) {
      setDetail(null);
      return;
    }
    const ctrl = new AbortController();
    setLoading(true);
    setNotFound(false);
    setError(null);
    setTab('summary');
    setFlameZoom(null);

    apiGet<TraceDetail>(`/api/traces/${encodeURIComponent(traceId)}`, undefined, ctrl.signal)
      .then((res) => setDetail(res))
      .catch((err) => {
        if (!ctrl.signal.aborted) {
          const msg = err instanceof Error ? err.message : 'Failed to load trace';
          if (msg.includes('404')) {
            setNotFound(true);
          } else {
            setError(msg);
          }
        }
      })
      .finally(() => {
        if (!ctrl.signal.aborted) setLoading(false);
      });

    return () => ctrl.abort();
  }, [traceId]);

  useEffect(() => {
    if (!traceId) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onClose();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [traceId, onClose]);

  const flameFrames = useMemo(() => {
    if (!detail) return [];
    if (detail.callTree) {
      const rootStart = new Date(detail.callTree.startTimestampUtc || detail.startTimestampUtc).getTime();
      return flattenCallTree(detail.callTree, rootStart);
    }
    const baseStart = new Date(detail.startTimestampUtc).getTime();
    return (detail.spans?.length ? detail.spans : [detail]).map((s, idx) => ({
      id: s.spanId || String(idx),
      name: s.operationName,
      component: s.category,
      depth: s.parentSpanId ? 1 : 0,
      startMs: Math.max(0, new Date(s.startTimestampUtc).getTime() - baseStart),
      durationMs: Math.max(0.05, s.durationMs),
      selfMs: s.durationMs,
      memoryBytes: s.memoryAllocatedBytes,
    }));
  }, [detail]);

  if (!traceId) return null;

  const spans = detail?.spans?.length ? detail.spans : detail ? [detail] : [];
  const traceStartMs = spans.length > 0 ? Math.min(...spans.map((s) => new Date(s.startTimestampUtc).getTime())) : 0;
  const totalTraceDur = Math.max(
    detail?.durationMs ?? 0,
    ...spans.map((s) => new Date(s.startTimestampUtc).getTime() - traceStartMs + s.durationMs),
    0.1
  );

  const filteredTags = (detail?.tags ?? []).filter(
    (tg) =>
      !tagSearch ||
      tg.key.toLowerCase().includes(tagSearch.toLowerCase()) ||
      tg.value.toLowerCase().includes(tagSearch.toLowerCase())
  );

  const hasNestedCallTree = Boolean(detail?.callTree && (detail.callTree.children?.length ?? 0) > 0);
  const hasMultiFrameFlame = flameFrames.length > 1;

  const tabs: Array<{ id: InspectorTab; label: string; icon: React.ReactNode }> = [
    { id: 'summary', label: t('TabOverview'), icon: <Layers className="h-3.5 w-3.5" /> },
    { id: 'waterfall', label: `${t('TabWaterfall')} (${spans.length})`, icon: <GitBranch className="h-3.5 w-3.5" /> },
    ...(hasNestedCallTree
      ? [{ id: 'calltree' as InspectorTab, label: t('TabCallTree'), icon: <ListTree className="h-3.5 w-3.5" /> }]
      : []),
    ...(hasMultiFrameFlame
      ? [{ id: 'flamegraph' as InspectorTab, label: t('TabFlameGraph'), icon: <Flame className="h-3.5 w-3.5" /> }]
      : []),
    { id: 'tags', label: `${t('TabTags')} (${detail?.tags?.length ?? 0})`, icon: <Tag className="h-3.5 w-3.5" /> },
    {
      id: 'logs',
      label: `${t('TabLogs')} (${(detail?.correlatedLogs?.length ?? 0) + (detail?.logs?.length ?? 0)})`,
      icon: <AlertTriangle className="h-3.5 w-3.5" />,
    },
  ];

  const zoomStart = flameZoom ? flameZoom.startMs : 0;
  const zoomTotal = flameZoom ? Math.max(0.05, flameZoom.durationMs) : Math.max(0.05, totalTraceDur);
  const maxDepth = flameFrames.reduce((m, f) => Math.max(m, f.depth), 0);

  return (
    <div className="fixed inset-0 z-[65] flex items-center justify-end bg-black/65 backdrop-blur-sm">
      <div className="fixed inset-0" onClick={onClose} />
      <div className="relative z-10 flex h-full w-full max-w-5xl flex-col border-s border-borderc-strong bg-surface-0 shadow-elevated">
        {/* Header */}
        <div className="flex items-start justify-between gap-3 border-b border-borderc-subtle bg-surface-1 px-5 py-4">
          <div className="min-w-0 space-y-1">
            <div className="flex flex-wrap items-center gap-2">
              {detail && <Badge tone={categoryTone(detail.category)}>{detail.category}</Badge>}
              {detail?.httpStatusCode && (
                <Badge tone={detail.httpStatusCode >= 500 ? 'error' : detail.httpStatusCode >= 400 ? 'warn' : 'ok'}>
                  HTTP {detail.httpStatusCode}
                </Badge>
              )}
              {detail?.exception && <Badge tone="error">{detail.exception.type}</Badge>}
              <h2 className="truncate font-mono text-sm font-semibold text-ink-primary">
                {detail?.operationName || t('TraceDetails')}
              </h2>
            </div>
            <div className="flex flex-wrap items-center gap-3 text-[11px] text-ink-muted font-mono">
              <button
                type="button"
                onClick={async () => {
                  await copyToClipboard(traceId);
                  onNotify(t('CopiedToClipboard'), 'ok');
                }}
                className="inline-flex items-center gap-1 hover:text-brand transition-colors"
              >
                <span>{traceId}</span>
                <Copy className="h-3 w-3" />
              </button>
              {detail && (
                <>
                  <span>·</span>
                  <span>{formatTimestamp(detail.startTimestampUtc)}</span>
                  <span>·</span>
                  <span className="text-ink-primary font-semibold">{formatDuration(detail.durationMs)}</span>
                  <span>·</span>
                  <span>{formatBytes(detail.memoryAllocatedBytes)}</span>
                </>
              )}
            </div>
          </div>
          <button
            type="button"
            onClick={onClose}
            className="rl-btn h-8 w-8 px-0 shrink-0"
            aria-label={t('Close')}
          >
            <X className="h-4 w-4" />
          </button>
        </div>

        {/* Tabs */}
        <div className="flex items-center gap-1 overflow-x-auto border-b border-borderc-subtle bg-surface-1 px-4 pt-2">
          {tabs.map((tb) => (
            <button
              key={tb.id}
              type="button"
              onClick={() => setTab(tb.id)}
              className={`inline-flex items-center gap-1.5 border-b-2 px-3 py-2 text-xs font-medium whitespace-nowrap transition-colors ${tab === tb.id
                ? 'border-brand text-brand'
                : 'border-transparent text-ink-secondary hover:text-ink-primary'
                }`}
            >
              {tb.icon}
              {tb.label}
            </button>
          ))}
        </div>

        {/* Body */}
        <div className="flex-1 overflow-y-auto p-5 space-y-4">
          {loading && <LoadingState />}

          {notFound && (
            <div className="rl-panel p-8 text-center space-y-2.5 max-w-lg mx-auto my-8">
              <div className="mx-auto flex h-11 w-11 items-center justify-center rounded-xl border border-amber-500/30 bg-amber-500/10 text-amber-500">
                <AlertTriangle className="h-5 w-5" />
              </div>
              <div className="text-sm font-semibold text-ink-primary">{t('TraceNotFoundTitle')}</div>
              <p className="text-xs leading-relaxed text-ink-secondary">{t('TraceNotFoundDesc')}</p>
              <div className="font-mono text-[11px] text-ink-muted break-all pt-1">{traceId}</div>
            </div>
          )}

          {error && (
            <div className="rl-panel">
              <ErrorState error={error} compact />
            </div>
          )}

          {!loading && !error && detail && tab === 'summary' && (
            <div className="space-y-4">
              {/* Stat Row */}
              <div className="grid grid-cols-2 sm:grid-cols-4 gap-3">
                <div className="rl-panel flex flex-col justify-between p-3.5">
                  <div className="text-[10px] font-medium uppercase tracking-wider text-ink-muted flex items-center gap-1.5">
                    <Clock className="h-3 w-3 text-blue-600 dark:text-blue-400" />
                    {t('ColDuration')}
                  </div>
                  <div className="mt-1.5 text-lg font-bold tabular-nums">{formatDuration(detail.durationMs)}</div>
                </div>
                <div className="rl-panel flex flex-col justify-between p-3.5">
                  <div className="text-[10px] font-medium uppercase tracking-wider text-ink-muted flex items-center gap-1.5">
                    <HardDrive className="h-3 w-3 text-violet-600 dark:text-violet-400" />
                    {t('ColMemory')}
                  </div>
                  <div className="mt-1.5 text-lg font-bold tabular-nums">{formatBytes(detail.memoryAllocatedBytes)}</div>
                </div>
                <div className="rl-panel flex flex-col justify-between p-3.5">
                  <div className="text-[10px] font-medium uppercase tracking-wider text-ink-muted">GC (0 / 1 / 2)</div>
                  <div className="mt-1.5 text-lg font-bold tabular-nums font-mono">
                    {detail.gen0Collections} / {detail.gen1Collections} / {detail.gen2Collections}
                  </div>
                </div>
                <div className="rl-panel flex flex-col justify-between p-3.5">
                  <div className="text-[10px] font-medium uppercase tracking-wider text-ink-muted flex items-center gap-1.5">
                    <Server className="h-3 w-3 text-cyan-600 dark:text-cyan-400" />
                    {t('ThreadInfo')}
                  </div>
                  <div className="mt-1.5 text-sm font-semibold font-mono truncate" title={`#${detail.threadId} ${detail.threadName || ''}`}>
                    #{detail.threadId} {detail.threadName || ''}
                  </div>
                </div>
              </div>

              {/* Metadata Grid */}
              <div className="rl-panel p-3.5 grid grid-cols-1 sm:grid-cols-3 gap-2.5 text-xs">
                <div className="rounded-lg border border-borderc-subtle bg-surface-2/70 px-3 py-2">
                  <div className="text-[10px] uppercase tracking-wider text-ink-muted">{t('LabelService')}</div>
                  <div className="mt-0.5 font-mono font-semibold truncate">{detail.serviceName || '—'}</div>
                </div>
                <div className="rounded-lg border border-borderc-subtle bg-surface-2/70 px-3 py-2">
                  <div className="text-[10px] uppercase tracking-wider text-ink-muted">{t('LabelEnvironment')}</div>
                  <div className="mt-0.5 font-mono font-semibold truncate">{detail.environment || '—'}</div>
                </div>
                <div className="rounded-lg border border-borderc-subtle bg-surface-2/70 px-3 py-2">
                  <div className="text-[10px] uppercase tracking-wider text-ink-muted">{t('LabelInstance')}</div>
                  <div className="mt-0.5 font-mono font-semibold truncate">{detail.instanceId || '—'}</div>
                </div>
                <div className="sm:col-span-3 rounded-lg border border-borderc-subtle bg-surface-2/70 px-3 py-2">
                  <div className="text-[10px] uppercase tracking-wider text-ink-muted">{t('ColEndpoint')}</div>
                  <div className="mt-0.5 font-mono font-semibold break-all">{detail.endpoint || detail.operationName}</div>
                </div>
              </div>

              {/* HTTP Details */}
              {detail.httpDetails && (
                <div className="rl-panel p-4 space-y-2">
                  <div className="flex items-center gap-2 text-xs font-semibold text-blue-600 dark:text-blue-400">
                    <Globe className="h-4 w-4" /> {t('HttpTelemetry')}
                  </div>
                  <div className="grid grid-cols-1 sm:grid-cols-2 gap-2 text-xs font-mono">
                    <div>{t('LabelMethod')}: <strong>{detail.httpDetails.method}</strong></div>
                    <div>{t('ColStatus')}: <strong>{detail.httpDetails.statusCode}</strong></div>
                    <div className="sm:col-span-2 break-all">URL: {detail.httpDetails.url}</div>
                    {detail.httpDetails.routeTemplate && (
                      <div className="sm:col-span-2">{t('LabelRouteTemplate')}: {detail.httpDetails.routeTemplate}</div>
                    )}
                  </div>
                </div>
              )}

              {/* SQL Details */}
              {detail.sqlDetails && (
                <div className="rl-panel p-4 space-y-2">
                  <div className="flex items-center justify-between text-xs font-semibold text-violet-600 dark:text-violet-400">
                    <span className="flex items-center gap-2"><Database className="h-4 w-4" /> {t('SqlCommand')}</span>
                    <span className="font-mono text-ink-muted">{detail.sqlDetails.database} · {detail.sqlDetails.provider}</span>
                  </div>
                  <pre className="rounded-lg bg-surface-2 dark:bg-surface-0 border border-borderc-subtle p-3 text-xs font-mono overflow-x-auto text-ink-primary whitespace-pre-wrap">
                    {detail.sqlDetails.commandText}
                  </pre>
                </div>
              )}

              {/* Redis Details */}
              {detail.redisDetails && (
                <div className="rl-panel p-4 space-y-2 text-xs font-mono">
                  <div className="font-sans font-semibold text-rose-600 dark:text-rose-400">{t('RedisCommand')}</div>
                  <div>{t('LabelCommand')}: <strong>{detail.redisDetails.command}</strong> · {t('LabelKey')}: <strong>{detail.redisDetails.key || '—'}</strong> · {t('ColEndpoint')}: {detail.redisDetails.endpoint || '—'}</div>
                </div>
              )}

              {/* Exception Card (High-contrast in both Light and Dark themes) */}
              {detail.exception && (
                <div className="rounded-xl border border-rose-500/35 bg-rose-500/[0.08] p-4 space-y-2.5">
                  <div className="flex items-center justify-between gap-2">
                    <span className="text-xs font-bold text-rose-700 dark:text-rose-400 font-mono break-all">
                      {detail.exception.type}
                    </span>
                    <button
                      type="button"
                      className="rl-btn h-7 text-[11px] shrink-0"
                      onClick={async () => {
                        await copyToClipboard(`${detail.exception!.type}: ${detail.exception!.message}\n${detail.exception!.stackTrace ?? ''}`);
                        onNotify(t('CopiedToClipboard'), 'ok');
                      }}
                    >
                      <Copy className="h-3 w-3" /> {t('Copy')}
                    </button>
                  </div>
                  <div className="text-xs text-ink-primary font-semibold break-words">
                    {detail.exception.message}
                  </div>
                  {detail.exception.stackTrace && (
                    <pre className="mt-2 max-h-64 overflow-auto rounded-lg bg-rose-50 dark:bg-surface-0/95 border border-rose-200 dark:border-rose-500/25 p-3 text-[11px] leading-relaxed font-mono text-rose-900 dark:text-rose-200 whitespace-pre">
                      {detail.exception.stackTrace}
                    </pre>
                  )}
                </div>
              )}
            </div>
          )}

          {!loading && !error && detail && tab === 'waterfall' && (
            <div className="rl-panel overflow-hidden">
              <div className="overflow-x-auto">
                <div className="min-w-[600px]">
                  {/* Time Ruler */}
                  <div className="grid grid-cols-12 border-b border-borderc-subtle bg-surface-2/70 px-3 py-2 text-[10px] font-mono text-ink-muted">
                    <div className="col-span-4">{t('ColOperation')}</div>
                    <div className="col-span-6 flex justify-between px-1">
                      <span>0 ms</span>
                      <span>{formatDuration(totalTraceDur * 0.25)}</span>
                      <span>{formatDuration(totalTraceDur * 0.5)}</span>
                      <span>{formatDuration(totalTraceDur * 0.75)}</span>
                      <span>{formatDuration(totalTraceDur)}</span>
                    </div>
                    <div className="col-span-2 text-end">{t('ColMemory')}</div>
                  </div>
                  <div className="divide-y divide-borderc-subtle">
                    {spans.map((sp, i) => {
                      const offsetMs = Math.max(0, new Date(sp.startTimestampUtc).getTime() - traceStartMs);
                      const leftPct = Math.min(96, (offsetMs / totalTraceDur) * 100);
                      const widthPct = Math.max(1.8, Math.min(100 - leftPct, (sp.durationMs / totalTraceDur) * 100));
                      const isErr = Boolean(sp.exception) || (sp.httpStatusCode != null && sp.httpStatusCode >= 500);
                      return (
                        <div
                          key={sp.spanId || i}
                          className="grid grid-cols-12 items-center gap-2 px-3 py-2.5 text-xs hover:bg-surface-2/60 transition-colors"
                        >
                          <div className="col-span-4 flex items-center gap-2 min-w-0" style={{ paddingInlineStart: sp.parentSpanId ? '16px' : '0px' }}>
                            <Badge tone={categoryTone(sp.category)}>{sp.category}</Badge>
                            <span className="truncate font-mono text-ink-primary" title={sp.operationName}>
                              {sp.operationName}
                            </span>
                          </div>
                          <div className="col-span-6 relative h-6 flex items-center">
                            <div className="absolute inset-x-0 h-5 rounded bg-surface-2/70" />
                            <div
                              className={`absolute h-5 rounded flex items-center px-1.5 text-[10px] font-mono font-semibold text-white shadow-sm overflow-hidden whitespace-nowrap ${isErr ? 'bg-rose-500' : categoryBarColor(sp.category)
                                }`}
                              style={{
                                insetInlineStart: `${leftPct}%`,
                                width: `${widthPct}%`,
                              }}
                              title={`${sp.operationName} · ${formatDuration(sp.durationMs)} (+${formatDuration(offsetMs)})`}
                            >
                              {widthPct > 16 ? formatDuration(sp.durationMs) : ''}
                            </div>
                            {widthPct <= 16 && (
                              <span
                                className="absolute text-[10px] font-mono text-ink-secondary tabular-nums"
                                style={{ insetInlineStart: `calc(${Math.min(80, leftPct + widthPct)}% + 6px)` }}
                              >
                                {formatDuration(sp.durationMs)}
                              </span>
                            )}
                          </div>
                          <div className="col-span-2 text-end font-mono text-[11px] text-ink-muted tabular-nums whitespace-nowrap">
                            {formatBytes(sp.memoryAllocatedBytes)}
                          </div>
                        </div>
                      );
                    })}
                  </div>
                </div>
              </div>
            </div>
          )}

          {!loading && !error && detail && tab === 'calltree' && (
            <div className="rl-panel overflow-hidden">
              {detail.callTree ? (
                <CallTreeRow node={detail.callTree} rootDuration={Math.max(0.1, detail.callTree.durationMs)} />
              ) : (
                <div className="p-8 text-center text-xs text-ink-muted">{t('NoData')}</div>
              )}
            </div>
          )}

          {!loading && !error && detail && tab === 'flamegraph' && (
            <div className="rl-panel p-4 space-y-3">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div className="text-xs text-ink-secondary">
                  {hoveredFrame ? (
                    <span className="font-mono">
                      <strong className="text-ink-primary">{hoveredFrame.name}</strong> ·{' '}
                      {t('TotalTime')}: <strong>{formatDuration(hoveredFrame.durationMs)}</strong> ·{' '}
                      {t('SelfTime')}: <strong>{formatDuration(hoveredFrame.selfMs)}</strong> ·{' '}
                      {formatBytes(hoveredFrame.memoryBytes)}
                    </span>
                  ) : (
                    <span>{t('FlameHint')}</span>
                  )}
                </div>
                {flameZoom && (
                  <button type="button" className="rl-btn h-7 text-[11px]" onClick={() => setFlameZoom(null)}>
                    <RotateCcw className="h-3 w-3" /> {t('ResetZoom')}
                  </button>
                )}
              </div>

              <div className="space-y-1.5 overflow-x-auto pb-2">
                {Array.from({ length: maxDepth + 1 }).map((_, depth) => {
                  const rowFrames = flameFrames.filter((f) => f.depth === depth);
                  return (
                    <div key={depth} className="relative h-8 w-full rounded bg-surface-2/40">
                      {rowFrames.map((frame) => {
                        const relStart = frame.startMs - zoomStart;
                        const relEnd = relStart + frame.durationMs;
                        if (relEnd <= 0 || relStart >= zoomTotal) return null;
                        const clampedStart = Math.max(0, relStart);
                        const clampedEnd = Math.min(zoomTotal, relEnd);
                        const leftPct = (clampedStart / zoomTotal) * 100;
                        const widthPct = Math.max(2, ((clampedEnd - clampedStart) / zoomTotal) * 100);
                        return (
                          <button
                            key={frame.id}
                            type="button"
                            onClick={() => setFlameZoom(frame)}
                            onMouseEnter={() => setHoveredFrame(frame)}
                            onMouseLeave={() => setHoveredFrame(null)}
                            style={{
                              insetInlineStart: `${leftPct}%`,
                              width: `${widthPct}%`,
                            }}
                            className={`absolute top-0.5 bottom-0.5 rounded px-2 text-start font-mono text-[11px] font-medium text-white truncate transition-opacity hover:opacity-90 border border-white/15 ${categoryBarColor(
                              frame.component
                            )}`}
                          >
                            {frame.name} ({formatDuration(frame.durationMs)})
                          </button>
                        );
                      })}
                    </div>
                  );
                })}
              </div>
            </div>
          )}

          {!loading && !error && detail && tab === 'tags' && (
            <div className="space-y-4">
              <div className="rl-panel overflow-hidden">
                <div className="rl-panel-header">
                  <span className="text-xs font-semibold">{t('Tags')}</span>
                  <SearchInput
                    value={tagSearch}
                    onChange={setTagSearch}
                    placeholder={t('FilterTagsPlaceholder')}
                    size="sm"
                    className="w-56"
                  />
                </div>
                {filteredTags.length > 0 ? (
                  <table className="rl-table">
                    <thead>
                      <tr>
                        <th className="w-1/3">{t('LabelKey')}</th>
                        <th>{t('LabelValue')}</th>
                      </tr>
                    </thead>
                    <tbody>
                      {filteredTags.map((tg, idx) => (
                        <tr key={`${tg.key}-${idx}`}>
                          <td className="font-mono text-brand font-medium">{tg.key}</td>
                          <td className="font-mono break-all text-ink-secondary">{tg.value}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                ) : (
                  <div className="p-6 text-center text-xs text-ink-muted">{t('NoTags')}</div>
                )}
              </div>

              <div className="rl-panel p-4 space-y-2">
                <div className="text-xs font-semibold">{t('Metrics')}</div>
                {detail.metrics?.length > 0 ? (
                  <div className="flex flex-wrap gap-2">
                    {detail.metrics.map((m, i) => (
                      <div key={i} className="rounded-lg border border-borderc-subtle bg-surface-2 px-3 py-2 text-xs">
                        <div className="text-[10px] font-mono text-ink-muted">{m.name}</div>
                        <div className="font-mono font-bold text-ink-primary">
                          {m.value} <span className="text-ink-muted font-normal">{m.unit}</span>
                        </div>
                      </div>
                    ))}
                  </div>
                ) : (
                  <div className="text-xs text-ink-muted">{t('NoMetrics')}</div>
                )}
              </div>
            </div>
          )}

          {!loading && !error && detail && tab === 'logs' && (
            <div className="space-y-4">
              {detail.exception && (
                <div className="rounded-xl border border-rose-500/35 bg-rose-500/[0.08] p-4 space-y-2">
                  <div className="flex items-center justify-between gap-2">
                    <span className="text-xs font-bold text-rose-700 dark:text-rose-400 font-mono">
                      {detail.exception.type}
                    </span>
                    <button
                      type="button"
                      className="rl-btn h-7 text-[11px]"
                      onClick={async () => {
                        await copyToClipboard(`${detail.exception!.type}: ${detail.exception!.message}\n${detail.exception!.stackTrace ?? ''}`);
                        onNotify(t('CopiedToClipboard'), 'ok');
                      }}
                    >
                      <Copy className="h-3 w-3" /> {t('Copy')}
                    </button>
                  </div>
                  <div className="text-xs font-semibold text-ink-primary break-words">{detail.exception.message}</div>
                  {detail.exception.stackTrace && (
                    <pre className="max-h-56 overflow-auto rounded-lg bg-rose-50 dark:bg-surface-0/95 border border-rose-200 dark:border-rose-500/25 p-3 text-[11px] leading-relaxed font-mono text-rose-900 dark:text-rose-200 whitespace-pre">
                      {detail.exception.stackTrace}
                    </pre>
                  )}
                </div>
              )}

              {detail.correlatedLogs?.length > 0 ? (
                <div className="rl-panel overflow-hidden">
                  <div className="overflow-x-auto">
                    <table className="rl-table min-w-[720px]">
                      <thead>
                        <tr>
                          <th className="whitespace-nowrap">{t('ColDate')}</th>
                          <th className="whitespace-nowrap">{t('ColSeverity')}</th>
                          <th className="whitespace-nowrap">{t('ColCategory')}</th>
                          <th>{t('ColMessage')}</th>
                        </tr>
                      </thead>
                      <tbody>
                        {detail.correlatedLogs.map((l, idx) => (
                          <tr key={l.id || idx}>
                            <td className="font-mono text-[11px] whitespace-nowrap text-ink-muted align-top">
                              {formatTimestamp(l.timestampUtc)}
                            </td>
                            <td className="align-top">
                              <Badge tone={severityTone(l.severity)}>{l.severity}</Badge>
                            </td>
                            <td className="font-mono text-[11px] text-ink-secondary whitespace-nowrap align-top">
                              {l.category}
                            </td>
                            <td className="font-mono text-xs text-ink-primary whitespace-pre-wrap break-words align-top">
                              {l.message}
                            </td>
                          </tr>
                        ))}
                      </tbody>
                    </table>
                  </div>
                </div>
              ) : detail.logs?.length > 0 ? (
                <div className="rl-panel p-4 space-y-1.5 font-mono text-xs overflow-x-auto">
                  {detail.logs.map((line, i) => (
                    <div key={i} className="rounded bg-surface-2 px-3 py-2 whitespace-pre-wrap break-words">
                      {line}
                    </div>
                  ))}
                </div>
              ) : !detail.exception ? (
                <div className="rl-panel p-8 text-center text-xs text-ink-muted">{t('NoLogs')}</div>
              ) : null}
            </div>
          )}
        </div>
      </div>
    </div>
  );
};
