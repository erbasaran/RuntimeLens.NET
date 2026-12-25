import React, { useMemo, useState } from 'react';
import { ArrowDownLeft, ArrowUpRight, Bell, FileText, GitBranch, List, Map as MapIcon, Network, Target, X } from 'lucide-react';
import type { HealthState, TopologyEdge, TopologyNode, TopologyResponse } from '../types';
import { useChartPalette } from '../components/EChart';
import { getNodeCaption, getNodeLabel, TopologyMap } from '../components/TopologyMap';
import { EmptyState, ErrorRate, FilterChip, HealthBadge, HealthIcon, QueryView, SearchInput, Segmented, Sparkline } from '../components/UiPrimitives';
import { formatDuration, formatNumber, formatPercent, formatRate, includesText } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { getHealthLabel, getNodeIcon, getTypeLabel } from '../lib/telemetry';
import { globalFilterParams } from '../lib/timeRange';
import { useQuery } from '../lib/useQuery';
import type { ViewProps } from './viewProps';

const PANEL_WIDTH = 344;
const SEVERITY_ORDER: Record<HealthState, number> = { critical: 0, warning: 1, healthy: 2, idle: 3 };

type NavigationProps = Pick<ViewProps, 'filters' | 'navigate'>;

export const TopologyView: React.FC<ViewProps> = ({ filters, refreshKey, params, setParams, navigate }) => {
  const { t } = usePrefs();
  const query = useQuery<TopologyResponse>('/api/topology', globalFilterParams(filters), refreshKey);
  const [search, setSearch] = useState('');
  const [states, setStates] = useState<HealthState[]>([]);
  // A map needs room; on a phone, the list tells more at a glance.
  const mode = params.mode === 'list' || (!params.mode && window.innerWidth < 640) ? 'list' : 'map';
  const selected = query.data?.nodes.find((n) => n.id === params.node);

  const matches = useMemo(() => {
    if (!query.data || (!search.trim() && states.length === 0)) return null;
    const nodes = query.data.nodes.filter(
      (n) => (states.length === 0 || states.includes(n.status)) && (!search.trim() || [getNodeLabel(n, t), n.system, n.target, getTypeLabel(n.type, t), getNodeCaption(n, t)].some((part) => includesText(part, search)))
    );
    return new Set(nodes.map((n) => n.id));
  }, [query.data, search, states, t]);

  return (
    <QueryView query={query}>
      {(data) => {
        const components = data.nodes.filter((n) => n.type !== 'clients');
        const count = (state: HealthState) => components.filter((n) => n.status === state).length;
        const services = components.filter((n) => n.type === 'service').length;
        return (
          <section className="rl-panel relative flex flex-col overflow-hidden">
            <header className="flex flex-wrap items-center gap-x-4 gap-y-2 border-b border-borderc-subtle px-4 py-2.5">
              <span className="text-xs text-ink-secondary">{t('TopologySummary', { services: formatNumber(services), dependencies: formatNumber(components.length - services) })}</span>
              <div className="flex flex-wrap items-center gap-1.5">
                {(['critical', 'warning', 'healthy', 'idle'] as const)
                  .filter((state) => count(state) > 0)
                  .map((state) => (
                    <FilterChip key={state} active={states.includes(state)} onClick={() => setStates((s) => (s.includes(state) ? s.filter((x) => x !== state) : [...s, state]))}>
                      <HealthIcon state={state} className="h-3 w-3" />
                      <span aria-hidden>{getHealthLabel(state, t)}</span>
                      <strong className="font-semibold tabular-nums">{formatNumber(count(state))}</strong>
                    </FilterChip>
                  ))}
              </div>
              <div className="ms-auto flex min-w-0 items-center gap-2 max-sm:w-full">
                <SearchInput value={search} onChange={setSearch} placeholder={t('TopologySearch')} className="min-w-0 flex-1 sm:w-52" />
                <Segmented
                  label={t('ViewMode')}
                  value={mode}
                  onChange={(id) => setParams({ mode: id })}
                  items={[
                    { id: 'map', label: t('ViewMap'), icon: <MapIcon className="h-3.5 w-3.5" /> },
                    { id: 'list', label: t('ViewList'), icon: <List className="h-3.5 w-3.5" /> },
                  ]}
                />
              </div>
            </header>

            <div className={`relative transition-opacity ${query.isStale ? 'opacity-50' : ''}`}>
              {components.length === 0 ? (
                <EmptyState icon={<Network className="h-5 w-5" />} title={t('TopologyEmpty')} subtitle={t('TopologyEmptyHint')} />
              ) : mode === 'map' ? (
                <TopologyMap topology={data} height="max(460px, calc(100vh - 14.125rem))" selectedId={params.node} onSelect={(id) => setParams({ node: id })} highlighted={matches} coveredWidth={selected ? PANEL_WIDTH + 12 : 0} />
              ) : (
                <ComponentTable data={data} nodes={components.filter((n) => !matches || matches.has(n.id))} selectedId={params.node ?? ''} onSelect={(id) => setParams({ node: id })} />
              )}
              {selected && <NodePanel node={selected} data={data} filters={filters} navigate={navigate} onSelect={(id) => setParams({ node: id })} />}
            </div>
            {data.hiddenNodeCount > 0 && <footer className="border-t border-borderc-subtle px-4 py-2 text-2xs text-ink-muted">{t('TopologyHidden', { count: formatNumber(data.hiddenNodeCount) })}</footer>}
          </section>
        );
      }}
    </QueryView>
  );
};

const NodePanel: React.FC<{ node: TopologyNode; data: TopologyResponse; onSelect: (id: string) => void } & NavigationProps> = ({ node, data, filters, navigate, onSelect }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const Icon = getNodeIcon(node.type);
  const isService = node.type === 'service';
  const isClients = node.type === 'clients';
  const outgoing = data.edges.filter((e) => e.source === node.id && e.target !== node.id);
  const incoming = data.edges.filter((e) => e.target === node.id && e.source !== node.id);

  const traceParams: Record<string, string> = isService ? {} : { dependencySystem: node.system, dependencyTarget: node.target, includeChildren: 'true' };
  const traceFilters = isService ? { service: node.label } : undefined;

  const stats: Array<[string, string]> = isClients
    ? [
        [t('Rps'), formatRate(node.rps)],
        [t('Calls'), formatNumber(node.count)],
      ]
    : [
        [t('Rps'), formatRate(node.rps)],
        [t('Calls'), formatNumber(node.count)],
        [t('ErrorRate'), formatPercent(node.errorRatePercent)],
        [t('AvgLatency'), formatDuration(node.avgLatencyMs)],
        [t('P95Latency'), formatDuration(node.p95LatencyMs)],
        [t(isService ? 'Instances' : 'Errors'), formatNumber(isService ? node.instanceCount : node.errorCount)],
      ];

  return (
    <aside
      aria-label={getNodeLabel(node, t)}
      className="rl-popover-in absolute z-10 flex flex-col overflow-hidden rounded-xl border border-borderc-strong bg-surface-1 shadow-elevated max-sm:inset-x-2 max-sm:bottom-2 max-sm:max-h-[70%] sm:end-3 sm:top-3 sm:max-h-[calc(100%-1.5rem)]"
      style={window.innerWidth >= 640 ? { width: PANEL_WIDTH } : undefined}
    >
      <div className="flex items-start gap-2.5 border-b border-borderc-subtle p-3.5">
        <span className={`flex h-9 w-9 shrink-0 items-center justify-center rounded-lg ${isService ? 'bg-brand-soft text-brand' : 'bg-surface-2 text-ink-secondary'}`}>
          <Icon className="h-4 w-4" aria-hidden />
        </span>
        <div className="min-w-0 flex-1">
          <div className="text-sm font-semibold break-words text-ink-primary">{getNodeLabel(node, t)}</div>
          <div className="mt-0.5 text-2xs text-ink-muted">
            {getNodeCaption(node, t)}
            {node.target && node.target !== node.label && <span className="block font-mono break-all">{node.target}</span>}
          </div>
        </div>
        <button type="button" onClick={() => onSelect('')} aria-label={t('Close')} className="rounded-lg p-1 text-ink-muted hover:bg-surface-2 hover:text-ink-primary">
          <X className="h-4 w-4" />
        </button>
      </div>

      <div className="min-h-0 flex-1 space-y-4 overflow-y-auto p-3.5">
        {!isClients && (
          <div className="flex flex-wrap items-center gap-1.5">
            <HealthBadge state={node.status} />
            {node.environments.map((env) => (
              <span key={env} className="rl-chip">
                {env}
              </span>
            ))}
          </div>
        )}
        {node.count > 0 && (
          <dl className="grid grid-cols-3 gap-x-3 gap-y-3">
            {stats.map(([label, value]) => (
              <div key={label} className="min-w-0">
                <dt className="truncate text-2xs text-ink-muted" title={label}>
                  {label}
                </dt>
                <dd className="mt-0.5 text-[0.8125rem] font-semibold text-ink-primary tabular-nums">{value}</dd>
              </div>
            ))}
          </dl>
        )}
        {node.series.length > 1 && node.count > 0 && (
          <div>
            <div className="mb-1 text-2xs text-ink-muted">{t('RequestsOverTime')}</div>
            <Sparkline values={node.series.map((p) => p.count)} color={palette.series[0]} height={36} />
          </div>
        )}

        <Connections title={t('CalledBy')} icon={<ArrowDownLeft className="h-3.5 w-3.5" />} edges={incoming} other="source" data={data} onSelect={onSelect} />
        <Connections title={t('CallsTo')} icon={<ArrowUpRight className="h-3.5 w-3.5" />} edges={outgoing} other="target" data={data} onSelect={onSelect} />

        {node.operations.length > 0 && (
          <div>
            <div className="mb-1 text-2xs font-medium text-ink-muted">{t('TopOperations')}</div>
            <ul>
              {node.operations.map((op) => (
                <li key={`${op.operationName}|${op.serviceName}`}>
                  <button type="button" onClick={() => navigate('traces', { ...traceParams, endpoint: op.operationName }, traceFilters)} className="flex w-full items-center gap-2 rounded-md px-1.5 py-1.5 text-start text-xs hover:bg-surface-2">
                    <span className="min-w-0 flex-1 truncate font-mono text-2xs" title={op.operationName}>
                      {op.operationName}
                    </span>
                    {op.errorCount > 0 && <ErrorRate percent={op.errorRatePercent} />}
                    <span className="shrink-0 text-ink-secondary tabular-nums" title={t('P95Latency')}>
                      {formatDuration(op.p95LatencyMs)}
                    </span>
                  </button>
                </li>
              ))}
            </ul>
          </div>
        )}
      </div>

      {!isClients && (
        <div className="flex flex-wrap gap-2 border-t border-borderc-subtle p-3">
          <button type="button" className="rl-btn-primary" onClick={() => navigate('traces', traceParams, traceFilters)}>
            <GitBranch className="h-3.5 w-3.5" />
            {t('NavTraces')}
          </button>
          {isService && (
            <>
              <button type="button" className="rl-btn" onClick={() => navigate('logs', {}, { service: node.label })}>
                <FileText className="h-3.5 w-3.5" />
                {t('ShortLogs')}
              </button>
              {node.activeAlerts > 0 && (
                <button type="button" className="rl-btn" onClick={() => navigate('alerts', {}, { service: node.label })}>
                  <Bell className="h-3.5 w-3.5" />
                  {t('NavAlerts')}
                </button>
              )}
              {filters.service !== node.label && (
                <button type="button" className="rl-btn" onClick={() => navigate('topology', { node: node.id }, { service: node.label })}>
                  <Target className="h-3.5 w-3.5" />
                  {t('FocusService')}
                </button>
              )}
            </>
          )}
        </div>
      )}
    </aside>
  );
};

const Connections: React.FC<{ title: string; icon: React.ReactNode; edges: TopologyEdge[]; other: 'source' | 'target'; data: TopologyResponse; onSelect: (id: string) => void }> = ({ title, icon, edges, other, data, onSelect }) => {
  const { t } = usePrefs();
  if (edges.length === 0) return null;
  const nodes = new Map(data.nodes.map((n) => [n.id, n]));
  const sorted = [...edges].sort((a, b) => SEVERITY_ORDER[a.status] - SEVERITY_ORDER[b.status] || (b.count ?? 0) - (a.count ?? 0));
  return (
    <div>
      <div className="mb-1 flex items-center gap-1.5 text-2xs font-medium text-ink-muted">
        {icon}
        {title}
      </div>
      <ul>
        {sorted.map((edge) => {
          const node = nodes.get(edge[other]);
          if (!node) return null;
          return (
            <li key={edge.id}>
              <button type="button" onClick={() => onSelect(node.id)} className="flex w-full items-center gap-2 rounded-md px-1.5 py-1.5 text-start text-xs hover:bg-surface-2">
                {node.type !== 'clients' && <HealthIcon state={edge.status} className="h-3.5 w-3.5" />}
                <span className="min-w-0 flex-1 truncate font-medium text-ink-primary" title={getNodeLabel(node, t)}>
                  {getNodeLabel(node, t)}
                </span>
                {edge.count !== null && (
                  <span className="shrink-0 text-2xs text-ink-secondary tabular-nums">
                    {formatRate(edge.rps)} · {formatDuration(edge.avgLatencyMs)}
                  </span>
                )}
              </button>
            </li>
          );
        })}
      </ul>
    </div>
  );
};

const ComponentTable: React.FC<{ data: TopologyResponse; nodes: TopologyNode[]; selectedId: string; onSelect: (id: string) => void }> = ({ data, nodes, selectedId, onSelect }) => {
  const { t } = usePrefs();
  const labels = new Map(data.nodes.map((n) => [n.id, getNodeLabel(n, t)]));
  const sorted = [...nodes].sort((a, b) => SEVERITY_ORDER[a.status] - SEVERITY_ORDER[b.status] || Number(b.type === 'service') - Number(a.type === 'service') || b.count - a.count);
  if (sorted.length === 0) return <EmptyState icon={<Network className="h-5 w-5" />} title={t('NoMatches')} />;
  return (
    <div className="min-h-[460px] overflow-x-auto">
      <table className="rl-table">
        <thead>
          <tr>
            <th>{t('Component')}</th>
            <th>{t('ColStatus')}</th>
            <th className="text-end">{t('Rps')}</th>
            <th className="text-end">{t('P95Latency')}</th>
            <th className="text-end">{t('ErrorRate')}</th>
            <th>{t('CalledBy')}</th>
            <th>{t('CallsTo')}</th>
          </tr>
        </thead>
        <tbody>
          {sorted.map((node) => {
            const Icon = getNodeIcon(node.type);
            const names = (edges: TopologyEdge[], key: 'source' | 'target') => edges.map((e) => labels.get(e[key])).join(', ');
            return (
              <tr key={node.id} onClick={() => onSelect(node.id === selectedId ? '' : node.id)} className={`cursor-pointer ${node.id === selectedId ? 'bg-brand-soft' : ''}`}>
                <td className="min-w-52">
                  <button type="button" className="flex items-center gap-2.5 text-start">
                    <Icon className={`h-4 w-4 shrink-0 ${node.type === 'service' ? 'text-brand' : 'text-ink-muted'}`} aria-hidden />
                    <span>
                      <span className="block font-semibold">{getNodeLabel(node, t)}</span>
                      <span className="block text-2xs text-ink-muted">{getNodeCaption(node, t)}</span>
                    </span>
                  </button>
                </td>
                <td>
                  <HealthBadge state={node.status} />
                </td>
                <td className="text-end tabular-nums">{formatRate(node.rps)}</td>
                <td className="text-end tabular-nums">{node.count > 0 ? formatDuration(node.p95LatencyMs) : '—'}</td>
                <td className="text-end tabular-nums">
                  <ErrorRate percent={node.errorRatePercent} />
                </td>
                <td className="max-w-60 truncate text-ink-secondary">{names(data.edges.filter((e) => e.target === node.id && e.source !== node.id), 'source') || '—'}</td>
                <td className="max-w-60 truncate text-ink-secondary">{names(data.edges.filter((e) => e.source === node.id && e.target !== node.id), 'target') || '—'}</td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
};
