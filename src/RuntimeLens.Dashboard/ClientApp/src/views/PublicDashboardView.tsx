import React, { useCallback, useEffect, useMemo, useState } from 'react';
import { Clock, Globe, Lock, Moon, RefreshCw, ShieldCheck, Sun } from 'lucide-react';
import type { DashboardWidget, PublicDashboardMeta, WidgetQueryResult } from '../types';
import { ApiError, apiGet, formatApiError, getBootConfig } from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { SelectDropdown } from '../components/SelectDropdown';
import { Badge, EmptyState, ErrorState } from '../components/UiPrimitives';
import { COL_SPAN_CLASSES, WidgetVisualization } from './DashboardsView';

interface PublicDashboardViewProps {
  token: string;
}

const RANGE_LABELS: Record<string, string> = {
  '5m': 'Range5m',
  '15m': 'Range15m',
  '30m': 'Range30m',
  '1h': 'Range1h',
  '3h': 'Range3h',
  '6h': 'Range6h',
  '12h': 'Range12h',
  '24h': 'Range24h',
  '7d': 'Range7d',
};

export const PublicDashboardView: React.FC<PublicDashboardViewProps> = ({ token }) => {
  const { t, lang, setLang, theme, toggleTheme, supportedLanguages } = usePrefs();
  const cfg = getBootConfig();

  const [meta, setMeta] = useState<PublicDashboardMeta | null>(null);
  const [notFound, setNotFound] = useState(false);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [retrySeq, setRetrySeq] = useState(0);
  const [loading, setLoading] = useState(true);
  const [range, setRange] = useState<string>('15m');
  const [refreshTick, setRefreshTick] = useState(0);
  const [isRefreshing, setIsRefreshing] = useState(false);
  const [widgetResults, setWidgetResults] = useState<Record<string, WidgetQueryResult>>({});

  const langOptions = useMemo(
    () =>
      supportedLanguages.map((l) => ({
        value: l.code,
        label: l.nativeName,
        description: l.englishName !== l.nativeName ? l.englishName : undefined,
        badge: l.direction === 'rtl' ? `${l.code.toUpperCase()} · RTL` : l.code.toUpperCase(),
      })),
    [supportedLanguages]
  );

  useEffect(() => {
    let cancelled = false;
    setLoading(true);
    setNotFound(false);
    setLoadError(null);

    apiGet<PublicDashboardMeta>(`/api/public/dashboards/${encodeURIComponent(token)}`)
      .then((res) => {
        if (cancelled) return;
        setMeta(res);
        setRange(res.defaultRange || '15m');
      })
      .catch((err) => {
        if (cancelled) return;
        if (err instanceof ApiError && err.status === 404) {
          setNotFound(true);
        } else {
          setLoadError(formatApiError(err, 'Failed to load public dashboard'));
        }
      })
      .finally(() => {
        if (!cancelled) setLoading(false);
      });

    return () => {
      cancelled = true;
    };
  }, [token, retrySeq]);

  const loadWidgets = useCallback(
    async (dash: PublicDashboardMeta, activeRange: string, signal?: AbortSignal) => {
      setIsRefreshing(true);
      try {
        const pairs = await Promise.all(
          dash.widgets.map(async (w) => {
            try {
              const res = await apiGet<WidgetQueryResult>(
                `/api/public/dashboards/${encodeURIComponent(token)}/widgets/${encodeURIComponent(w.id)}`,
                { range: activeRange },
                signal
              );
              return [w.id, res] as const;
            } catch {
              return [w.id, undefined] as const;
            }
          })
        );
        if (signal?.aborted) return;
        const next: Record<string, WidgetQueryResult> = {};
        for (const [id, res] of pairs) {
          if (res) next[id] = res;
        }
        setWidgetResults(next);
      } finally {
        if (!signal?.aborted) setIsRefreshing(false);
      }
    },
    [token]
  );

  useEffect(() => {
    if (!meta) return;
    const ctrl = new AbortController();
    loadWidgets(meta, range, ctrl.signal);
    return () => ctrl.abort();
  }, [meta, range, refreshTick, loadWidgets]);

  const rangeOptions = useMemo(
    () =>
      (meta?.allowedRanges ?? ['15m', '1h', '6h', '24h']).map((code) => ({
        value: code,
        label: RANGE_LABELS[code] ? t(RANGE_LABELS[code]) : code,
      })),
    [meta, t]
  );

  if (loading) {
    return (
      <div className="flex min-h-screen items-center justify-center bg-surface-0 text-xs text-ink-muted">
        {t('Loading')}
      </div>
    );
  }

  if (loadError) {
    return (
      <div className="min-h-screen bg-surface-0 text-ink-primary flex items-center justify-center p-6">
        <div className="rl-panel max-w-md w-full">
          <ErrorState error={loadError} onRetry={() => setRetrySeq((n) => n + 1)} />
        </div>
      </div>
    );
  }

  if (notFound || !meta) {
    return (
      <div className="flex min-h-screen items-center justify-center bg-surface-0 p-6">
        <div className="rl-panel max-w-md w-full p-8 text-center space-y-3">
          <div className="mx-auto flex h-12 w-12 items-center justify-center rounded-2xl border border-amber-500/30 bg-amber-500/10 text-amber-600 dark:text-amber-400">
            <Lock className="h-5 w-5" />
          </div>
          <h1 className="text-base font-semibold text-ink-primary">{t('PublicNotFoundTitle')}</h1>
          <p className="text-xs leading-relaxed text-ink-secondary">{t('PublicNotFoundDesc')}</p>
        </div>
      </div>
    );
  }

  return (
    <div className="flex min-h-screen flex-col bg-surface-0 text-ink-primary">
      {/* Standalone Hardened Read-Only Public Header */}
      <header className="sticky top-0 z-30 border-b border-borderc-subtle bg-surface-1/90 backdrop-blur-md">
        <div className="mx-auto flex min-h-[58px] w-full max-w-[1920px] flex-wrap items-center justify-between gap-3 px-4 py-2.5 lg:px-5">
          <div className="flex items-center gap-3 min-w-0">
            <div className="flex h-9 w-9 shrink-0 items-center justify-center rounded-xl bg-surface-2 border border-borderc-strong shadow-sm overflow-hidden">
              <img src={cfg.iconUrl} alt="RuntimeLens" className="h-7 w-7 object-contain" draggable={false} />
            </div>
            <div className="min-w-0">
              <div className="flex flex-wrap items-center gap-2">
                <h1 className="truncate text-sm sm:text-base font-semibold tracking-tight text-ink-primary">
                  {meta.name}
                </h1>
                <Badge tone="ok">
                  <ShieldCheck className="h-3 w-3" />
                  {t('PublicReadOnlyBadge')}
                </Badge>
              </div>
              {meta.description && (
                <p className="truncate text-[11px] text-ink-muted max-w-2xl">{meta.description}</p>
              )}
            </div>
          </div>

          <div className="flex flex-wrap items-center gap-2">
            {meta.allowTimeRangeSelection && rangeOptions.length > 1 && (
              <SelectDropdown
                size="md"
                align="end"
                searchable={false}
                value={range}
                options={rangeOptions}
                onChange={setRange}
                icon={<Clock className="h-3.5 w-3.5 text-brand" />}
                minMenuWidth={170}
              />
            )}

            <button
              type="button"
              onClick={() => setRefreshTick((n) => n + 1)}
              title={t('Refresh')}
              className="rl-btn h-8 w-8 px-0"
            >
              <RefreshCw className={`h-3.5 w-3.5 ${isRefreshing ? 'animate-spin text-brand' : ''}`} />
            </button>

            <SelectDropdown
              size="md"
              align="end"
              searchable={false}
              value={lang}
              options={langOptions}
              onChange={setLang}
              icon={<Globe className="h-3.5 w-3.5 text-brand" />}
              ariaLabel="Language"
              minMenuWidth={205}
            />

            <button
              type="button"
              onClick={toggleTheme}
              title={theme === 'dark' ? t('ThemeLight') : t('ThemeDark')}
              className="rl-btn h-8 w-8 px-0"
              aria-label="Toggle theme"
            >
              {theme === 'dark' ? (
                <Sun className="h-3.5 w-3.5 text-amber-400" />
              ) : (
                <Moon className="h-3.5 w-3.5 text-indigo-600" />
              )}
            </button>
          </div>
        </div>
      </header>

      {/* Public 12-Column Widget Grid */}
      <main className="mx-auto w-full max-w-[1920px] flex-1 p-4 lg:p-5">
        {meta.widgets.length > 0 ? (
          <div className="grid grid-cols-1 md:grid-cols-12 gap-4">
            {meta.widgets.map((w) => {
              const spanCls = COL_SPAN_CLASSES[w.w] ?? 'md:col-span-6 xl:col-span-6';
              const widgetStub: DashboardWidget = {
                id: w.id,
                title: w.title,
                description: w.description,
                type: w.type,
                dataSource: 'OverviewKpis',
                x: 0,
                y: 0,
                w: w.w,
                h: w.h,
                warningThreshold: w.warningThreshold,
                criticalThreshold: w.criticalThreshold,
              };
              return (
                <div key={w.id} className={`rl-panel flex flex-col overflow-hidden ${spanCls}`}>
                  <div className="rl-panel-header">
                    <span className="truncate text-xs font-semibold text-ink-primary">{w.title}</span>
                    <Badge tone="neutral">{w.type}</Badge>
                  </div>
                  <div className="flex-1">
                    <WidgetVisualization widget={widgetStub} result={widgetResults[w.id]} />
                  </div>
                </div>
              );
            })}
          </div>
        ) : (
          <div className="rl-panel">
            <EmptyState icon={<ShieldCheck className="h-5 w-5" />} title={t('NoData')} />
          </div>
        )}
      </main>
    </div>
  );
};
