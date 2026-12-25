import React, { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { Bell, Maximize, Minus, Plus, RotateCw } from 'lucide-react';
import type { HealthState, TopologyEdge, TopologyNode, TopologyResponse } from '../types';
import { formatDuration, formatNumber, formatPercent, formatRate } from '../lib/format';
import { type GraphLayout, layoutGraph, type Point, pointOnCurve, toPath } from '../lib/graphLayout';
import { type Translate, usePrefs } from '../lib/i18n';
import { getHealthLabel, getNodeIcon, getSystemName, getTypeLabel } from '../lib/telemetry';
import { useViewport } from '../lib/viewport';
import { HealthIcon } from './UiPrimitives';

const NODE_WIDTH = 204;
const NODE_HEIGHT = 84;
/** Columns move closer together before the map is scaled down. */
const MIN_COLUMN_GAP = 64;
/** The small map shows no numbers on its connections, so they need less room. */
const COMPACT_COLUMN_GAP = 44;
const USUAL_COLUMN_GAP = 156;
/** Wide panels use their width for the distance between the columns. */
const MAX_COLUMN_GAP = 340;
const ROW_GAP = 26;
const MAX_ROW_GAP = 64;
const PADDING = 28;
const MIN_ZOOM = 0.15;
const MAX_ZOOM = 2.5;
/** A map with few components fills a large screen without becoming a poster. */
const MAX_FIT_ZOOM = 1.3;
/** Below this size, details are not readable anymore and only names are shown, but larger. */
const DETAIL_ZOOM = 0.58;
const MAX_ANIMATED_EDGES = 40;
const LABEL_HEIGHT = 18;
/** Below this scale the numbers on the connections only appear for the selected part. */
const LABEL_ZOOM = 0.85;

const EDGE_COLORS: Record<HealthState, string> = {
  healthy: 'var(--map-edge)',
  idle: 'var(--map-edge)',
  warning: 'var(--status-warn)',
  critical: 'var(--status-crit)',
};

export const getNodeLabel = (node: TopologyNode, t: Translate): string => (node.type === 'clients' ? t('TopologyClients') : node.label);

export function getNodeCaption(node: TopologyNode, t: Translate): string {
  if (node.type === 'clients') return t('TopologyClientsHint');
  if (node.type !== 'service') return node.system ? getSystemName(node.system) : getTypeLabel(node.type, t);
  return node.instanceCount > 1 ? t('InstanceCount', { count: formatNumber(node.instanceCount) }) : getTypeLabel('service', t);
}

const isExternal = (type: string): boolean => type === 'http' || type === 'rpc';

interface View {
  x: number;
  y: number;
  zoom: number;
}

interface TopologyMapProps {
  topology: TopologyResponse;
  height: number | string;
  selectedId?: string;
  onSelect: (id: string) => void;
  /** Nodes that match the current search; all others step back. */
  highlighted?: Set<string> | null;
  /** Space at the end side that a panel covers. */
  coveredWidth?: number;
  /** Overview size: no controls and no moving. */
  compact?: boolean;
}

/** Layout and label positions only depend on the structure and the language direction, never on the changing numbers. */
function useLayout(topology: TopologyResponse, mirrored: boolean, available: { width: number; height: number }, maxZoom: number, minColumnGap: number): GraphLayout {
  const structure = useMemo(
    () => JSON.stringify([topology.nodes.map((n) => [n.id, n.type, n.label]).sort(), topology.edges.map((e) => [e.id, e.source, e.target]).sort()]),
    [topology]
  );
  const create = useCallback(
    (columnGap: number, rowGap = ROW_GAP) =>
      layoutGraph(
        topology.nodes.map((n) => ({
          id: n.id,
          sortKey: `${n.type === 'service' ? '0' : isExternal(n.type) ? '2' : '1'}${n.type}${n.label}`.toLowerCase(),
          isFirst: n.type === 'clients',
          group: n.type === 'service' || n.type === 'clients' ? undefined : isExternal(n.type) ? 'external' : 'data',
        })),
        [...topology.edges].sort((a, b) => a.id.localeCompare(b.id)),
        { nodeWidth: NODE_WIDTH, nodeHeight: NODE_HEIGHT, columnGap, rowGap, mirrored }
      ),
    [structure, mirrored]
  );
  const usual = useMemo(() => create(USUAL_COLUMN_GAP), [create]);
  const gaps = Math.round((usual.width - NODE_WIDTH) / (NODE_WIDTH + USUAL_COLUMN_GAP));
  // The tighter side decides about the scale. What is left of the other one goes between the columns or the rows.
  const minWidth = (gaps + 1) * NODE_WIDTH + gaps * minColumnGap;
  const zoom = Math.min(maxZoom, available.height / Math.max(1, usual.height), available.width / minWidth);
  const gap = gaps < 1 || available.width === 0 || zoom <= 0 ? USUAL_COLUMN_GAP : Math.floor(Math.min(MAX_COLUMN_GAP, Math.max(minColumnGap, (available.width / zoom - (gaps + 1) * NODE_WIDTH) / gaps)));
  const rows = Math.max(1, Math.round((usual.height + ROW_GAP) / (NODE_HEIGHT + ROW_GAP)));
  const rowGap = zoom <= 0 ? ROW_GAP : Math.floor(Math.min(MAX_ROW_GAP, Math.max(ROW_GAP, available.height / zoom / rows - NODE_HEIGHT)));
  return useMemo(() => (gap === USUAL_COLUMN_GAP && rowGap === ROW_GAP ? usual : create(gap, rowGap)), [create, usual, gap, rowGap]);
}

interface EdgeLabel extends Point {
  text: string;
  width: number;
}

/** Puts every label on its line where it covers no card and no other label; a label without a free place appears when pointing at the line. */
function placeLabels(edges: TopologyEdge[], layout: GraphLayout): Map<string, EdgeLabel & { fits: boolean }> {
  const placed: EdgeLabel[] = [];
  const labels = new Map<string, EdgeLabel & { fits: boolean }>();
  const cards = [...layout.nodes.values()];
  const coversCard = (at: Point, width: number) =>
    cards.some((card) => at.x + width / 2 > card.x - 3 && at.x - width / 2 < card.x + NODE_WIDTH + 3 && at.y + LABEL_HEIGHT / 2 > card.y && at.y - LABEL_HEIGHT / 2 < card.y + NODE_HEIGHT);
  const outgoing = new Map<string, number>();
  for (const e of edges) outgoing.set(e.source, (outgoing.get(e.source) ?? 0) + 1);

  // The busiest connections get a place first.
  for (const edge of [...edges].sort((a, b) => (b.count ?? 0) - (a.count ?? 0))) {
    const points = layout.edges.get(edge.id);
    if (!points || edge.count === null) continue;
    const text = `${formatRate(edge.rps)} · ${formatDuration(edge.avgLatencyMs)}`;
    const width = text.length * 5.9 + 14;
    const last = points.length - 1;
    const positions = (outgoing.get(edge.source) ?? 0) > 1 ? [0.66, 0.5, 0.8, 0.35] : [0.5, 0.34, 0.66, 0.2];
    // Lines which pass other columns have room next to the cards there; all others only between two columns.
    const passing = points.slice(1, Math.max(1, last - 1)).map((point, i) => pointOnCurve(point, points[i + 2], 0.5));
    const ends = positions.flatMap((position) => (last > 1 ? [pointOnCurve(points[last - 1], points[last], position), pointOnCurve(points[0], points[1], position)] : [pointOnCurve(points[0], points[1], position)]));
    const candidates = [...ends, ...passing];
    const free = candidates.find((c) => !coversCard(c, width) && !placed.some((p) => Math.abs(p.x - c.x) < (p.width + width) / 2 + 2 && Math.abs(p.y - c.y) < LABEL_HEIGHT));
    const label = { ...(free ?? candidates[0]), text, width };
    if (free) placed.push(label);
    labels.set(edge.id, { ...label, fits: Boolean(free) });
  }
  return labels;
}

export const TopologyMap: React.FC<TopologyMapProps> = ({ topology, height, selectedId = '', onSelect, highlighted = null, coveredWidth = 0, compact = false }) => {
  const { t, dir, lang } = usePrefs();
  const [available, setAvailable] = useState({ width: 0, height: 0 });
  const maxFitZoom = useViewport().scale * (compact ? 1 : MAX_FIT_ZOOM);
  const layout = useLayout(topology, dir === 'rtl', available, maxFitZoom, compact ? COMPACT_COLUMN_GAP : MIN_COLUMN_GAP);
  const container = useRef<HTMLDivElement | null>(null);
  const [view, setView] = useState<View>({ x: 0, y: 0, zoom: 1 });
  const [isReady, setIsReady] = useState(false);
  const [hoveredNode, setHoveredNode] = useState('');
  const [hoveredEdge, setHoveredEdge] = useState('');
  /** Set once the user moved the map; from then on it is not adjusted automatically. */
  const isMoved = useRef(false);
  const viewRef = useRef(view);
  viewRef.current = view;

  const fit = useCallback(() => {
    const element = container.current;
    if (!element || element.clientWidth === 0) return;
    const zoom = Math.min(maxFitZoom, Math.max(MIN_ZOOM, Math.min((element.clientWidth - 2 * PADDING) / Math.max(1, layout.width), (element.clientHeight - 2 * PADDING) / Math.max(1, layout.height))));
    isMoved.current = false;
    setView({ zoom, x: (element.clientWidth - layout.width * zoom) / 2, y: (element.clientHeight - layout.height * zoom) / 2 });
    setIsReady(true);
  }, [layout, maxFitZoom]);

  useLayoutEffect(() => {
    const measure = () => {
      const width = Math.max(0, (container.current?.clientWidth ?? 0) - 2 * PADDING);
      const height = Math.max(0, (container.current?.clientHeight ?? 0) - 2 * PADDING);
      setAvailable((size) => (size.width === width && size.height === height ? size : { width, height }));
    };
    measure();
    fit();
    const observer = new ResizeObserver(() => {
      measure();
      if (!isMoved.current) fit();
    });
    if (container.current) observer.observe(container.current);
    return () => observer.disconnect();
  }, [fit]);

  const zoomAt = useCallback((factor: number, origin?: Point) => {
    const element = container.current;
    if (!element) return;
    const center = origin ?? { x: element.clientWidth / 2, y: element.clientHeight / 2 };
    isMoved.current = true;
    setView((v) => {
      const zoom = Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, v.zoom * factor));
      const ratio = zoom / v.zoom;
      return { zoom, x: center.x - (center.x - v.x) * ratio, y: center.y - (center.y - v.y) * ratio };
    });
  }, []);

  // The wheel scrolls the page as everywhere else; with Ctrl, or by pinching a touchpad, it zooms.
  useEffect(() => {
    const element = container.current;
    if (!element || compact) return;
    const onWheel = (event: WheelEvent) => {
      if (!event.ctrlKey && !event.metaKey) return;
      event.preventDefault();
      const rect = element.getBoundingClientRect();
      zoomAt(Math.exp(-Math.max(-50, Math.min(50, event.deltaY)) * 0.01), { x: event.clientX - rect.left, y: event.clientY - rect.top });
    };
    element.addEventListener('wheel', onWheel, { passive: false });
    return () => element.removeEventListener('wheel', onWheel);
  }, [compact, zoomAt]);

  const pointers = useRef(new Map<number, Point>());
  const dragged = useRef(false);
  const onPointerDown = (event: React.PointerEvent) => {
    if (compact || (event.pointerType === 'mouse' && event.button !== 0)) return;
    pointers.current.set(event.pointerId, { x: event.clientX, y: event.clientY });
    dragged.current = false;
  };
  const onPointerMove = (event: React.PointerEvent) => {
    const previous = pointers.current.get(event.pointerId);
    if (!previous) return;
    const [dx, dy] = [event.clientX - previous.x, event.clientY - previous.y];
    if (!dragged.current && Math.hypot(dx, dy) < 4) return;
    if (!dragged.current) {
      dragged.current = true;
      event.currentTarget.setPointerCapture(event.pointerId);
    }
    isMoved.current = true;
    const others = [...pointers.current].filter(([id]) => id !== event.pointerId).map(([, point]) => point);
    pointers.current.set(event.pointerId, { x: event.clientX, y: event.clientY });
    if (others.length === 0) {
      setView((v) => ({ ...v, x: v.x + dx, y: v.y + dy }));
    } else {
      const rect = event.currentTarget.getBoundingClientRect();
      const other = others[0];
      const factor = Math.hypot(event.clientX - other.x, event.clientY - other.y) / Math.max(1, Math.hypot(previous.x - other.x, previous.y - other.y));
      zoomAt(factor, { x: other.x - rect.left, y: other.y - rect.top });
    }
  };
  const onPointerUp = (event: React.PointerEvent) => {
    pointers.current.delete(event.pointerId);
  };

  // A node selected from a list or behind the detail panel moves into the visible part.
  useEffect(() => {
    const element = container.current;
    const position = layout.nodes.get(selectedId);
    if (!element || !position || compact) return;
    const v = viewRef.current;
    const isRtl = dir === 'rtl';
    const left = isRtl ? coveredWidth : 0;
    const right = element.clientWidth - (isRtl ? 0 : coveredWidth);
    const [x, y] = [position.x * v.zoom + v.x, position.y * v.zoom + v.y];
    const [w, h] = [NODE_WIDTH * v.zoom, NODE_HEIGHT * v.zoom];
    const dx = x < left + 12 ? left + 12 - x : x + w > right - 12 ? right - 12 - x - w : 0;
    const dy = y < 12 ? 12 - y : y + h > element.clientHeight - 12 ? element.clientHeight - 12 - y - h : 0;
    if (dx !== 0 || dy !== 0) {
      isMoved.current = true;
      setView({ ...v, x: v.x + dx, y: v.y + dy });
    }
  }, [selectedId, layout, coveredWidth, compact, dir]);

  const activeId = hoveredNode || selectedId;
  const neighborhood = useMemo(() => {
    if (!activeId || !topology.nodes.some((n) => n.id === activeId)) return null;
    const edges = topology.edges.filter((e) => e.source === activeId || e.target === activeId);
    return { nodes: new Set([activeId, ...edges.flatMap((e) => [e.source, e.target])]), edges: new Set(edges.map((e) => e.id)) };
  }, [activeId, topology]);

  const labels = useMemo(() => placeLabels(topology.edges, layout), [topology, layout, lang]);
  const loops = useMemo(() => new Map(topology.edges.filter((e) => e.source === e.target).map((e) => [e.source, e])), [topology]);
  const isFar = view.zoom < DETAIL_ZOOM;
  const showsLabels = view.zoom >= LABEL_ZOOM && !compact;
  const animates = topology.edges.length <= MAX_ANIMATED_EDGES;

  const isNodeDimmed = (id: string) => (highlighted !== null && !highlighted.has(id)) || (neighborhood !== null && !neighborhood.nodes.has(id));
  const isEdgeDimmed = (e: TopologyEdge) => (neighborhood !== null ? !neighborhood.edges.has(e.id) : highlighted !== null && !(highlighted.has(e.source) && highlighted.has(e.target)));

  return (
    <div
      ref={container}
      dir="ltr"
      role="group"
      aria-label={t('NavTopology')}
      onPointerDown={onPointerDown}
      onPointerMove={onPointerMove}
      onPointerUp={onPointerUp}
      onPointerCancel={onPointerUp}
      onLostPointerCapture={onPointerUp}
      onPointerLeave={(event) => event.pointerType === 'mouse' && !dragged.current && onPointerUp(event)}
      onClick={(event) => {
        if (!dragged.current && !compact && event.target === event.currentTarget) onSelect('');
      }}
      className={`rl-map relative overflow-hidden ${compact ? '' : 'rl-map-grid cursor-grab touch-none active:cursor-grabbing'}`}
      style={{ height }}
    >
      <div className="pointer-events-none absolute top-0 left-0 origin-top-left" style={{ width: layout.width, height: layout.height, transform: `translate(${view.x}px, ${view.y}px) scale(${view.zoom})`, visibility: isReady ? 'visible' : 'hidden' }}>
        <svg width={layout.width} height={layout.height} className="absolute inset-0 overflow-visible" aria-hidden>
          <defs>
            {(Object.keys(EDGE_COLORS) as HealthState[]).map((state) => (
              <marker key={state} id={`rl-arrow-${state}-${compact ? 'c' : 'f'}`} viewBox="0 0 8 8" refX="7" refY="4" markerWidth="8" markerHeight="8" markerUnits="userSpaceOnUse" orient="auto">
                <path d="M0,0.5 L8,4 L0,7.5 Z" fill={EDGE_COLORS[state]} />
              </marker>
            ))}
          </defs>
          {topology.edges.map((edge) => {
            const points = layout.edges.get(edge.id);
            if (!points) return null;
            const path = toPath(points);
            const isActive = hoveredEdge === edge.id || Boolean(neighborhood?.edges.has(edge.id));
            const width = 1.4 + Math.min(3.2, Math.log10((edge.count ?? 0) + 1) * 0.65);
            return (
              <g key={edge.id} style={{ opacity: isEdgeDimmed(edge) ? 0.12 : 1, transition: 'opacity 150ms' }}>
                <path
                  d={path}
                  fill="none"
                  stroke={isActive && edge.status === 'healthy' ? 'var(--accent)' : EDGE_COLORS[edge.status]}
                  strokeWidth={isActive ? width + 0.6 : width}
                  strokeDasharray={edge.count === null || edge.status === 'idle' ? '5 5' : undefined}
                  markerEnd={`url(#rl-arrow-${edge.status}-${compact ? 'c' : 'f'})`}
                />
                {animates && (edge.count ?? 0) > 0 && <path d={path} fill="none" stroke="var(--map-flow)" strokeWidth={Math.max(1.6, width)} strokeLinecap="round" className="rl-flow" />}
                {!compact && <path d={path} fill="none" stroke="transparent" strokeWidth={16} style={{ pointerEvents: 'stroke' }} onPointerEnter={() => setHoveredEdge(edge.id)} onPointerLeave={() => setHoveredEdge('')} />}
              </g>
            );
          })}
        </svg>

        {topology.edges.map((edge) => {
          const label = labels.get(edge.id);
          const isActive = hoveredEdge === edge.id || (showsLabels && Boolean(neighborhood?.edges.has(edge.id)));
          if (!label || compact || !(isActive || (showsLabels && label.fits)) || (isEdgeDimmed(edge) && !isActive)) return null;
          return (
            <span
              key={edge.id}
              className={`absolute flex h-4.5 items-center gap-1 rounded-full border bg-surface-1 px-1.5 text-[0.625rem] font-medium whitespace-nowrap tabular-nums ${isActive ? 'z-10 border-borderc-strong text-ink-primary' : 'border-borderc-subtle text-ink-secondary'}`}
              style={{ left: label.x, top: label.y, transform: `translate(-50%, -50%) scale(${Math.max(1, 0.95 / view.zoom)})` }}
            >
              {label.text}
              {edge.errorCount > 0 && <span className={edge.status === 'critical' ? 'text-crit-ink' : 'text-warn-ink'}>· {formatPercent(edge.errorRatePercent)}</span>}
            </span>
          );
        })}

        {topology.nodes.map((node) => {
          const position = layout.nodes.get(node.id);
          if (!position) return null;
          return (
            <NodeCard
              key={node.id}
              node={node}
              position={position}
              isFar={isFar}
              zoom={view.zoom}
              isSelected={node.id === selectedId}
              isDimmed={isNodeDimmed(node.id)}
              loop={loops.get(node.id)}
              onHover={compact ? undefined : setHoveredNode}
              onSelect={() => {
                if (!dragged.current) onSelect(node.id === selectedId ? '' : node.id);
              }}
            />
          );
        })}
      </div>

      {!compact && (
        <div className="absolute bottom-3 left-3 flex overflow-hidden rounded-lg border border-borderc-subtle bg-surface-1 shadow-panel">
          {[
            { label: t('ZoomOut'), icon: <Minus className="h-3.5 w-3.5" />, onClick: () => zoomAt(1 / 1.25) },
            { label: t('ZoomIn'), icon: <Plus className="h-3.5 w-3.5" />, onClick: () => zoomAt(1.25) },
            { label: t('ZoomFit'), icon: <Maximize className="h-3.5 w-3.5" />, onClick: fit },
          ].map((control) => (
            <button key={control.label} type="button" onClick={control.onClick} title={control.label} aria-label={control.label} className="flex h-8 w-8 items-center justify-center border-e border-borderc-subtle text-ink-secondary last:border-e-0 hover:bg-surface-2 hover:text-ink-primary">
              {control.icon}
            </button>
          ))}
        </div>
      )}
    </div>
  );
};

const STATUS_BORDERS: Record<HealthState, string> = {
  healthy: 'border-borderc-strong hover:border-brand/60',
  idle: 'border-dashed border-borderc-strong hover:border-brand/60',
  warning: 'border-warn/60 hover:border-warn',
  critical: 'border-crit/70 hover:border-crit',
};

/** Lets long names wrap at their separators instead of within a word. */
const splitName = (name: string): React.ReactNode =>
  (name.match(/[^.:/_-]+[.:/_-]*|[.:/_-]+/g) ?? [name]).map((part, index) => (
    <React.Fragment key={index}>
      {index > 0 && <wbr />}
      {part}
    </React.Fragment>
  ));

const NodeCard: React.FC<{
  node: TopologyNode;
  position: Point;
  isFar: boolean;
  zoom: number;
  isSelected: boolean;
  isDimmed: boolean;
  loop?: TopologyEdge;
  onHover?: (id: string) => void;
  onSelect: () => void;
}> = ({ node, position, isFar, zoom, isSelected, isDimmed, loop, onHover, onSelect }) => {
  const { t, dir } = usePrefs();
  const Icon = getNodeIcon(node.type);
  const label = getNodeLabel(node, t);
  const caption = getNodeCaption(node, t);
  const isService = node.type === 'service';
  const isClients = node.type === 'clients';
  // Text keeps a readable size while the map around it gets smaller, as far as the card has room for it.
  const fontSize = (size: number, largest: number) => ({ fontSize: Math.max(size, Math.min(largest, (size * 0.95) / zoom)) });
  const isTight = zoom < 0.85;

  return (
    <button
      type="button"
      dir={dir}
      onClick={onSelect}
      onPointerEnter={() => onHover?.(node.id)}
      onPointerLeave={() => onHover?.('')}
      aria-pressed={isSelected}
      aria-label={`${label}, ${caption}, ${getHealthLabel(node.status, t)}`}
      title={isFar ? `${label} · ${caption}` : undefined}
      className={`pointer-events-auto absolute flex flex-col justify-center gap-2 rounded-xl border bg-surface-1 text-start shadow-panel transition-[border-color,opacity] ${isFar ? 'px-2.5' : 'px-3'} ${STATUS_BORDERS[node.status]} ${isSelected ? 'ring-2 ring-brand' : ''}`}
      style={{ left: position.x, top: position.y, width: NODE_WIDTH, height: NODE_HEIGHT, opacity: isDimmed ? 0.25 : 1 }}
    >
      {isFar ? (
        <span className="flex w-full items-center gap-2">
          {node.status !== 'healthy' && (
            <span className="absolute -end-3 -top-3 rounded-full bg-surface-1">
              <HealthIcon state={node.status} className="h-8 w-8" />
            </span>
          )}
          <Icon className={`h-7 w-7 shrink-0 ${isService ? 'text-brand' : 'text-ink-muted'}`} aria-hidden />
          <span className="line-clamp-2 min-w-0 flex-1 leading-tight font-semibold break-words text-ink-primary" style={{ fontSize: Math.min(28, 12 / zoom) }}>
            {splitName(label)}
          </span>
        </span>
      ) : (
        <>
          <span className="flex w-full items-center gap-2.5">
            <span className={`flex h-8 w-8 shrink-0 items-center justify-center rounded-lg ${isService ? 'bg-brand-soft text-brand' : 'bg-surface-2 text-ink-secondary'}`}>
              <Icon className="h-4 w-4" aria-hidden />
            </span>
            <span className="min-w-0 flex-1">
              <span className="block truncate leading-tight font-semibold text-ink-primary" style={fontSize(13, 17)} title={label}>
                {label}
              </span>
              <span className="mt-0.5 flex items-center gap-1.5 text-ink-muted" style={fontSize(11, 14)}>
                <span className="min-w-0 flex-1 truncate leading-tight">{caption}</span>
                {node.activeAlerts > 0 && (
                  <span className="inline-flex shrink-0 items-center gap-0.5 text-2xs font-semibold text-crit-ink" title={t('ActiveAlerts')}>
                    <Bell className="h-3 w-3" aria-hidden />
                    {node.activeAlerts}
                  </span>
                )}
                {!isClients && <HealthIcon state={node.status} className="h-3.5 w-3.5 shrink-0" />}
              </span>
            </span>
          </span>
          <span className="flex w-full items-center justify-between gap-2 whitespace-nowrap text-ink-secondary tabular-nums" style={fontSize(11, 14)}>
            {node.status === 'idle' ? (
              <span className="text-ink-muted">{t('NoTraffic')}</span>
            ) : (
              <>
                <span title={t('Rps')}>{formatRate(node.rps)}</span>
                {!isClients && <span title={t('P95Latency')}>P95 {formatDuration(node.p95LatencyMs)}</span>}
                {!isClients && (
                  <span title={t('ErrorRate')} className={node.errorCount > 0 ? (node.status === 'critical' ? 'text-crit-ink' : 'text-warn-ink') : 'text-ink-muted'}>
                    {!isTight && `${t('ErrorShort')} `}
                    {formatPercent(node.errorRatePercent)}
                  </span>
                )}
                {loop && (
                  <span title={t('CallsItself')} className="text-ink-muted">
                    <RotateCw className="h-3 w-3" aria-hidden />
                  </span>
                )}
              </>
            )}
          </span>
        </>
      )}
    </button>
  );
};
