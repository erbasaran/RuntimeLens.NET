import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Copy, Download, Globe, LayoutGrid, Pencil, Plus, Save, Trash2, Upload } from 'lucide-react';
import type { DashboardDefinition, DashboardWidget, GlobalFilterState, WidgetQueryResult } from '../types';
import { ShareDashboardDrawer } from '../components/ShareDashboardDrawer';
import { ConfirmModal, EmptyState, ErrorState, LoadingState, SlideOverDrawer } from '../components/UiPrimitives';
import { WidgetEditor } from '../components/WidgetEditor';
import { EditableGrid, WidgetCard } from '../components/WidgetGrid';
import { WidgetView } from '../components/WidgetView';
import { apiGet, apiMutate, formatApiError, isAbortError } from '../lib/api';
import { getBootConfig, hasRolePermission } from '../lib/config';
import { usePrefs } from '../lib/i18n';
import { resolveFilterBounds } from '../lib/timeRange';
import { createId, getTitle, useBodyHeight, WIDGET_SOURCES } from '../lib/widgets';
import type { ViewProps } from './viewProps';

interface WidgetState {
  result?: WidgetQueryResult;
  error?: unknown;
}

const getQueryKey = (w: DashboardWidget): string => JSON.stringify([w.dataSource, w.type, w.metricName ?? '', w.category ?? '', w.limit ?? 10]);

/** Loads the data of all widgets. Widgets that ask the same share one request, and shown data stays until the new one arrives. */
function useWidgetData(widgets: DashboardWidget[], filters: GlobalFilterState, refreshKey: number): Record<string, WidgetState> {
  const [states, setStates] = useState<Record<string, WidgetState>>({});
  const queries = JSON.stringify(Array.from(new Set(widgets.map(getQueryKey))).sort());

  useEffect(() => {
    const controller = new AbortController();
    // One range for all of them, so the server reads the telemetry only once.
    const range = resolveFilterBounds(filters);
    for (const key of JSON.parse(queries) as string[]) {
      const [dataSource, widgetType, metricName, category, limit] = JSON.parse(key) as [string, string, string, string, number];
      const body = { dataSource, widgetType, metricName, category, limit, serviceName: filters.service, environment: filters.env, instanceId: filters.instance, ...range };
      apiMutate<WidgetQueryResult>('POST', '/api/dashboards/query', body, controller.signal)
        .then((result) => setStates((s) => ({ ...s, [key]: { result } })))
        .catch((error: unknown) => {
          if (!isAbortError(error)) setStates((s) => ({ ...s, [key]: { ...s[key], error } }));
        });
    }
    return () => controller.abort();
  }, [queries, filters, refreshKey]);

  return states;
}

const createWidget = (patch: Partial<DashboardWidget>): DashboardWidget => ({ id: createId('w'), title: '', type: 'AreaChart', dataSource: 'LatencySeries', x: 0, y: 0, w: 6, h: 2, limit: 10, ...patch });

function readDashboard(content: string): DashboardDefinition {
  const value = JSON.parse(content) as Partial<DashboardDefinition> | null;
  if (!value || typeof value.name !== 'string' || !Array.isArray(value.widgets) || value.widgets.some((w) => !w || !(w.dataSource in WIDGET_SOURCES))) throw new Error('Not a dashboard');
  return { ...value, name: value.name, widgets: value.widgets.map((w) => ({ ...w, id: createId('w') })), id: createId('dash'), isDefault: false };
}

const WidgetPlaceholder: React.FC<{ widget: DashboardWidget; children: React.ReactNode }> = ({ widget, children }) => (
  <div className="flex items-center justify-center overflow-hidden" style={{ minHeight: useBodyHeight(widget) }}>
    {children}
  </div>
);

export const DashboardsView: React.FC<ViewProps> = ({ filters, refreshKey, params, setParams, inspect, selectRange, notify }) => {
  const { t } = usePrefs();
  const isAdmin = hasRolePermission('Admin');
  const [dashboards, setDashboards] = useState<DashboardDefinition[] | null>(null);
  const [loadError, setLoadError] = useState<unknown>(null);
  const [draft, setDraft] = useState<DashboardDefinition | null>(null);
  const [editedWidget, setEditedWidget] = useState<{ widget: DashboardWidget; isNew: boolean } | null>(null);
  const [isCreating, setIsCreating] = useState(false);
  const [isSharing, setIsSharing] = useState(false);
  const [isSaving, setIsSaving] = useState(false);
  const [confirm, setConfirm] = useState<'delete' | 'discard' | null>(null);
  const importInput = useRef<HTMLInputElement | null>(null);

  const load = useCallback(async () => {
    setLoadError(null);
    try {
      setDashboards(await apiGet<DashboardDefinition[]>('/api/dashboards'));
    } catch (error) {
      setLoadError(error);
    }
  }, []);
  useEffect(() => void load(), [load]);

  const active = dashboards?.find((d) => d.id === params.dashboard) ?? dashboards?.[0] ?? null;
  const shown = draft ?? active;
  const widgets = useMemo(() => shown?.widgets ?? [], [shown]);
  const states = useWidgetData(widgets, filters, refreshKey);
  const isChanged = Boolean(draft && active && JSON.stringify(draft) !== JSON.stringify(active));

  // Closing the page would lose the changes.
  useEffect(() => {
    if (!isChanged) return;
    const warn = (event: BeforeUnloadEvent) => event.preventDefault();
    window.addEventListener('beforeunload', warn);
    return () => window.removeEventListener('beforeunload', warn);
  }, [isChanged]);

  const attempt = async (action: () => Promise<void>, message: string) => {
    setIsSaving(true);
    try {
      await action();
      notify(message, 'ok');
    } catch (error) {
      notify(formatApiError(error, t('RequestFailed')), 'error');
    } finally {
      setIsSaving(false);
    }
  };
  const add = (dashboard: DashboardDefinition, isEdited = false) =>
    attempt(async () => {
      const saved = await apiMutate<DashboardDefinition>('POST', '/api/dashboards', dashboard);
      setDashboards((list) => [...(list ?? []), saved]);
      setParams({ dashboard: saved.id });
      setIsCreating(false);
      if (isEdited) setDraft(saved);
    }, t('SavedMsg'));
  const save = () =>
    attempt(async () => {
      if (!draft) return;
      const saved = await apiMutate<DashboardDefinition>('PUT', `/api/dashboards/${encodeURIComponent(draft.id)}`, { ...draft, name: draft.name.trim() || active?.name });
      setDashboards((list) => (list ?? []).map((d) => (d.id === saved.id ? saved : d)));
      setDraft(null);
    }, t('SavedMsg'));
  const remove = () =>
    attempt(async () => {
      if (!active) return;
      await apiMutate('DELETE', `/api/dashboards/${encodeURIComponent(active.id)}`);
      setDashboards((list) => (list ?? []).filter((d) => d.id !== active.id));
      setParams({ dashboard: '' });
    }, t('DashboardDeleted'));

  const create = (name: string) =>
    add(
      {
        id: createId('dash'),
        name,
        widgets: [
          createWidget({ title: t('KeyFigures'), type: 'StatPanel', dataSource: 'OverviewKpis', w: 12, h: 1 }),
          createWidget({ title: t('Source_ThroughputSeries'), type: 'StackedBar', dataSource: 'ThroughputSeries' }),
          createWidget({ title: t('Source_LatencySeries') }),
        ],
      },
      true
    );

  const exportJson = () => {
    if (!active) return;
    // The link of a shared dashboard is a secret and does not belong into a file.
    const { publicToken: _token, publicExpiresAtUtc: _expiry, isPublic: _isPublic, ...content } = active;
    const link = document.createElement('a');
    link.href = URL.createObjectURL(new Blob([JSON.stringify(content, null, 2)], { type: 'application/json' }));
    link.download = `${active.name.replace(/[^\p{L}\p{N}]+/gu, '-').replace(/^-|-$/g, '') || active.id}.json`;
    link.click();
    URL.revokeObjectURL(link.href);
  };
  const importJson = async (file: File) => {
    let dashboard: DashboardDefinition;
    try {
      dashboard = readDashboard(await file.text());
    } catch {
      notify(t('InvalidJsonFile'), 'error');
      return;
    }
    await add(dashboard);
  };

  const saveWidget = (widget: DashboardWidget) => {
    setDraft((d) => d && { ...d, widgets: editedWidget?.isNew ? [...d.widgets, widget] : d.widgets.map((w) => (w.id === widget.id ? widget : w)) });
    setEditedWidget(null);
  };

  if (!dashboards) return <section className="rl-panel">{loadError ? <ErrorState error={loadError} onRetry={() => void load()} /> : <LoadingState />}</section>;

  const renderWidget = (widget: DashboardWidget) => {
    const { result, error } = states[getQueryKey(widget)] ?? {};
    if (result) return <WidgetView widget={widget} result={result} onInspect={draft ? undefined : inspect} onSelectRange={draft ? undefined : selectRange} />;
    return <WidgetPlaceholder widget={widget}>{error ? <span className="px-4 text-center text-xs text-crit-ink">{formatApiError(error, t('RequestFailed'))}</span> : <LoadingState compact />}</WidgetPlaceholder>;
  };

  return (
    <div className="space-y-4">
      {draft ? (
        <div className="rl-panel sticky top-2 z-20 flex flex-wrap items-center gap-2 border-brand/45! p-3">
          <input
            type="text"
            maxLength={120}
            value={getTitle(draft.name, t)}
            onChange={(event) => setDraft({ ...draft, name: event.target.value })}
            aria-label={t('DashboardName')}
            className="rl-input min-w-48 flex-1 font-semibold sm:max-w-sm"
          />
          <button type="button" className="rl-btn" disabled={draft.widgets.length >= 50} onClick={() => setEditedWidget({ widget: createWidget({ title: t('Source_LatencySeries') }), isNew: true })}>
            <Plus className="h-3.5 w-3.5" />
            {t('AddWidget')}
          </button>
          <span className="hidden text-2xs text-ink-muted lg:inline">{t('DragToReorderHint')}</span>
          <div className="ms-auto flex gap-2">
            <button type="button" className="rl-btn" onClick={() => (isChanged ? setConfirm('discard') : setDraft(null))}>
              {t('Cancel')}
            </button>
            <button type="button" className="rl-btn-primary" disabled={isSaving || !isChanged} onClick={() => void save()}>
              <Save className="h-3.5 w-3.5" />
              {t('Save')}
            </button>
          </div>
        </div>
      ) : (
        <div className="flex flex-wrap items-center justify-between gap-2.5">
          <div role="tablist" aria-label={t('NavDashboards')} className="flex min-w-0 flex-wrap items-center gap-1.5">
            {dashboards.map((d) => (
              <button
                key={d.id}
                type="button"
                role="tab"
                aria-selected={d.id === active?.id}
                onClick={() => setParams({ dashboard: d.id })}
                className={`rl-btn max-w-72 ${d.id === active?.id ? 'border-brand/45 bg-brand-soft text-brand' : ''}`}
              >
                <span className="truncate">{getTitle(d.name, t)}</span>
                {d.isPublic && <Globe className="h-3 w-3 shrink-0 text-ok-ink" aria-label={t('PublicBadge')} />}
              </button>
            ))}
            {isAdmin && (
              <button type="button" className="rl-btn" onClick={() => setIsCreating(true)}>
                <Plus className="h-3.5 w-3.5" />
                {t('NewDashboard')}
              </button>
            )}
          </div>
          <div className="flex flex-wrap items-center gap-1.5">
            {isAdmin && active && getBootConfig().publicDashboardsEnabled !== false && (
              <button type="button" className="rl-btn" onClick={() => setIsSharing(true)}>
                <Globe className={`h-3.5 w-3.5 ${active.isPublic ? 'text-ok-ink' : ''}`} />
                {t('SharePublic')}
              </button>
            )}
            {isAdmin && (
              <>
                {active && <IconButton icon={<Copy className="h-3.5 w-3.5" />} label={t('Duplicate')} onClick={() => void add({ ...active, id: createId('dash'), name: t('CopyOf', { name: getTitle(active.name, t) }), isDefault: false })} />}
                <IconButton icon={<Upload className="h-3.5 w-3.5" />} label={t('ImportJson')} onClick={() => importInput.current?.click()} />
              </>
            )}
            {active && <IconButton icon={<Download className="h-3.5 w-3.5" />} label={t('ExportDashJson')} onClick={exportJson} />}
            {isAdmin && active && !active.isDefault && <IconButton danger icon={<Trash2 className="h-3.5 w-3.5" />} label={t('Delete')} onClick={() => setConfirm('delete')} />}
            {isAdmin && active && (
              <button type="button" className="rl-btn-primary" onClick={() => setDraft(active)}>
                <Pencil className="h-3.5 w-3.5" />
                {t('Edit')}
              </button>
            )}
          </div>
          <input
            ref={importInput}
            type="file"
            accept="application/json,.json"
            className="hidden"
            onChange={(event) => {
              const file = event.target.files?.[0];
              if (file) void importJson(file);
              event.target.value = '';
            }}
          />
        </div>
      )}

      {widgets.length === 0 ? (
        <section className="rl-panel">
          <EmptyState icon={<LayoutGrid className="h-5 w-5" />} title={t(active ? 'DashboardEmpty' : 'NoDashboards')} subtitle={isAdmin ? t('DashboardEmptyHint') : undefined} />
        </section>
      ) : draft ? (
        <EditableGrid widgets={widgets} onChange={(next) => setDraft((d) => d && { ...d, widgets: next })} onEdit={(widget) => setEditedWidget({ widget, isNew: false })} renderWidget={renderWidget} />
      ) : (
        <div className="grid grid-cols-1 gap-4 md:grid-cols-12">
          {widgets.map((widget) => (
            <WidgetCard key={widget.id} widget={widget}>
              {renderWidget(widget)}
            </WidgetCard>
          ))}
        </div>
      )}

      <WidgetEditor widget={editedWidget?.widget ?? null} isNew={editedWidget?.isNew ?? false} onSave={saveWidget} onClose={() => setEditedWidget(null)} />
      {isSharing && active && (
        <ShareDashboardDrawer dashboard={active} notify={notify} onClose={() => setIsSharing(false)} onShared={(share) => setDashboards((list) => (list ?? []).map((d) => (d.id === active.id ? { ...d, ...share } : d)))} />
      )}
      <NewDashboardDrawer open={isCreating} isSaving={isSaving} onClose={() => setIsCreating(false)} onCreate={(name) => void create(name)} />
      <ConfirmModal
        open={confirm !== null}
        danger
        title={t(confirm === 'delete' ? 'DeleteDashboard' : 'DiscardChanges')}
        message={confirm === 'delete' ? t('DeleteDashboardConfirm', { name: getTitle(active?.name ?? '', t) }) : t('DiscardChangesConfirm')}
        confirmLabel={t(confirm === 'delete' ? 'Delete' : 'Discard')}
        cancelLabel={t('Cancel')}
        onCancel={() => setConfirm(null)}
        onConfirm={() => {
          if (confirm === 'delete') void remove();
          else setDraft(null);
          setConfirm(null);
        }}
      />
    </div>
  );
};

const IconButton: React.FC<{ icon: React.ReactNode; label: string; danger?: boolean; onClick: () => void }> = ({ icon, label, danger, onClick }) => (
  <button type="button" className={`${danger ? 'rl-btn-danger' : 'rl-btn'} w-8 px-0`} onClick={onClick} title={label} aria-label={label}>
    {icon}
  </button>
);

const NewDashboardDrawer: React.FC<{ open: boolean; isSaving: boolean; onClose: () => void; onCreate: (name: string) => void }> = ({ open, isSaving, onClose, onCreate }) => {
  const { t } = usePrefs();
  const [name, setName] = useState('');
  useEffect(() => {
    if (open) setName('');
  }, [open]);
  return (
    <SlideOverDrawer
      open={open}
      onClose={onClose}
      size="sm"
      icon={<LayoutGrid className="h-4 w-4" />}
      title={t('NewDashboard')}
      footer={
        <div className="flex justify-end gap-2">
          <button type="button" className="rl-btn" onClick={onClose}>
            {t('Cancel')}
          </button>
          <button type="submit" form="rl-new-dashboard" className="rl-btn-primary" disabled={!name.trim() || isSaving}>
            {t('Create')}
          </button>
        </div>
      }
    >
      <form
        id="rl-new-dashboard"
        onSubmit={(event) => {
          event.preventDefault();
          if (name.trim()) onCreate(name.trim());
        }}
      >
        <label className="block space-y-1.5">
          <span className="rl-label">{t('DashboardName')}</span>
          <input type="text" autoFocus maxLength={120} value={name} onChange={(event) => setName(event.target.value)} className="rl-input w-full" />
        </label>
      </form>
    </SlideOverDrawer>
  );
};
