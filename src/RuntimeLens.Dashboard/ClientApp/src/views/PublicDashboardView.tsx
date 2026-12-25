import React, { useEffect, useState } from 'react';
import { Clock, LayoutGrid, Lock, RefreshCw, ShieldCheck } from 'lucide-react';
import type { PublicDashboardMeta, PublicDashboardResults, PublicDashboardWidgetMeta } from '../types';
import { SelectDropdown } from '../components/SelectDropdown';
import { ConnectionBadge, LanguagePicker, ThemeButton } from '../components/TopBar';
import { Badge, EmptyState, ErrorState, LoadingState } from '../components/UiPrimitives';
import { WidgetCard } from '../components/WidgetGrid';
import { WidgetView } from '../components/WidgetView';
import { ApiError } from '../lib/api';
import { getBootConfig } from '../lib/config';
import { usePrefs } from '../lib/i18n';
import { type QueryResult, useQuery } from '../lib/useQuery';
import { getTitle, useBodyHeight } from '../lib/widgets';

const Centered: React.FC<{ children: React.ReactNode }> = ({ children }) => (
  <main className="flex min-h-screen items-center justify-center bg-surface-0 p-4">
    <div className="rl-panel w-full max-w-md">{children}</div>
  </main>
);

/** Read-only page behind a shared link. It refreshes itself, because such links often run on a wall display. */
export const PublicDashboardView: React.FC<{ token: string }> = ({ token }) => {
  const { t } = usePrefs();
  const path = `/api/public/dashboards/${encodeURIComponent(token)}`;
  const [refreshKey, setRefreshKey] = useState(0);
  const [selectedRange, setSelectedRange] = useState('');
  const query = useQuery<PublicDashboardMeta>(path, undefined, refreshKey);
  const results = useQuery<PublicDashboardResults>(`${path}/widgets`, { range: selectedRange }, refreshKey);
  const { data } = query;
  const refreshMs = Math.max(15, data?.cacheSeconds ?? 15) * 1000;

  useEffect(() => {
    const id = setInterval(() => {
      if (document.visibilityState === 'visible') setRefreshKey((n) => n + 1);
    }, refreshMs);
    return () => clearInterval(id);
  }, [refreshMs]);

  const title = data ? getTitle(data.name, t) : '';
  useEffect(() => {
    if (title) document.title = `${title} · RuntimeLens`;
  }, [title]);

  if (query.error instanceof ApiError && query.error.kind === 'notFound') {
    return (
      <Centered>
        <EmptyState icon={<Lock className="h-5 w-5" />} title={t('PublicNotFoundTitle')} subtitle={t('PublicNotFoundDesc')} />
      </Centered>
    );
  }
  if (!data) return <Centered>{query.error ? <ErrorState error={query.error} onRetry={query.reload} /> : <LoadingState />}</Centered>;

  const range = selectedRange || data.defaultRange;
  return (
    <div className="flex min-h-screen flex-col bg-surface-0 text-ink-primary">
      <header className="sticky top-0 z-30 flex flex-wrap items-center justify-between gap-x-4 gap-y-2 border-b border-borderc-subtle bg-surface-1 px-4 py-2.5 lg:px-6">
        <div className="flex min-w-0 items-center gap-3">
          <img src={getBootConfig().iconUrl} alt="" className="h-8 w-8 shrink-0 object-contain" draggable={false} />
          <div className="min-w-0">
            <div className="flex flex-wrap items-center gap-2">
              <h1 className="truncate text-sm font-semibold tracking-tight">{title}</h1>
              <Badge tone="neutral">
                <ShieldCheck className="h-3 w-3" aria-hidden />
                {t('PublicReadOnlyBadge')}
              </Badge>
              <ConnectionBadge isLive />
            </div>
            {data.description && title === data.name && <p className="truncate text-2xs text-ink-muted">{data.description}</p>}
          </div>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          {data.allowTimeRangeSelection && data.allowedRanges.length > 1 && (
            <SelectDropdown align="end" searchable={false} value={range} options={data.allowedRanges.map((id) => ({ value: id, label: t(`Range${id}`, id) }))} onChange={setSelectedRange} icon={<Clock className="h-3.5 w-3.5" />} ariaLabel={t('TimeRange')} />
          )}
          <button type="button" onClick={() => setRefreshKey((n) => n + 1)} title={t('Refresh')} aria-label={t('Refresh')} className="rl-btn w-8 px-0">
            <RefreshCw className="h-3.5 w-3.5" />
          </button>
          <LanguagePicker />
          <ThemeButton />
        </div>
      </header>

      <main className="w-full flex-1 p-4 lg:p-6">
        {data.widgets.length > 0 ? (
          <div className="grid grid-cols-1 gap-4 md:grid-cols-12">
            {data.widgets.map((widget) => (
              <WidgetCard key={widget.id} widget={widget}>
                <PublicWidget widget={widget} query={results} />
              </WidgetCard>
            ))}
          </div>
        ) : (
          <section className="rl-panel">
            <EmptyState icon={<LayoutGrid className="h-5 w-5" />} title={t('DashboardEmpty')} />
          </section>
        )}
      </main>
    </div>
  );
};

const PublicWidget: React.FC<{ widget: PublicDashboardWidgetMeta; query: QueryResult<PublicDashboardResults> }> = ({ widget, query }) => {
  const { t } = usePrefs();
  const result = query.data?.results[widget.id];
  const minHeight = useBodyHeight(widget);
  if (result) {
    return (
      <div className={`transition-opacity ${query.isStale ? 'opacity-50' : ''}`}>
        <WidgetView widget={widget} result={result} />
      </div>
    );
  }
  return (
    <div className="flex items-center justify-center p-4 text-center text-xs text-ink-muted" style={{ minHeight }}>
      {query.error ? <ErrorState error={query.error} onRetry={query.reload} compact /> : query.data ? t('NoData') : <LoadingState compact />}
    </div>
  );
};
