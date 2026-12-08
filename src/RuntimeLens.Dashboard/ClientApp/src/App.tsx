import React, { useCallback, useEffect, useRef, useState } from 'react';
import { RefreshCw, WifiOff } from 'lucide-react';
import type { CurrentUserInfo, GlobalFilterState, NavViewId, OverviewResponse, SettingsResponse } from './types';
import {
  apiGet,
  apiMutate,
  checkBackendHealth,
  type ConnectionState,
  formatApiError,
  getBootConfig,
  getDefaultTimeRange,
  globalFilterParams,
  isAbortError,
  subscribeConnectionState,
} from './lib/api';
import { AppPreferencesProvider, usePrefs } from './lib/i18n';
import { Sidebar } from './components/Sidebar';
import { TopBar } from './components/TopBar';
import { GlobalFilterBar } from './components/GlobalFilterBar';
import { ConfirmModal, ToastItem, ToastStack } from './components/UiPrimitives';
import { TraceInspectorModal } from './components/TraceInspectorModal';
import { CompareModal } from './components/CompareModal';
import { OverviewView } from './views/OverviewView';
import { DashboardsView } from './views/DashboardsView';
import { PublicDashboardView } from './views/PublicDashboardView';
import { LoginView } from './views/LoginView';
import { UsersAuditView } from './views/UsersAuditView';
import { ProfileView } from './views/ProfileView';
import { TracesView } from './views/TracesView';
import { LogsView } from './views/LogsView';
import { ApmView } from './views/ApmView';
import { DependenciesView } from './views/DependenciesView';
import { MetricsRuntimeView } from './views/MetricsRuntimeView';
import { AlertsView, ExceptionsView, SettingsView } from './views/ExceptionsAlertsSettingsViews';

const VALID_VIEWS: NavViewId[] = [
  'overview',
  'dashboards',
  'logs',
  'traces',
  'apm',
  'dependencies',
  'metrics',
  'exceptions',
  'alerts',
  'users',
  'profile',
  'settings',
];

const DashboardShell: React.FC = () => {
  const {
    t,
    autoRefreshMs,
    setAutoRefreshMs,
    sidebarCollapsed,
    toggleSidebar,
  } = usePrefs();
  const cfg = getBootConfig();
  const [currentUser, setCurrentUser] = useState<CurrentUserInfo | null>(cfg.currentUser ?? null);
  const canAccessUsers = Boolean(cfg.userManagementEnabled && currentUser?.role === 'Admin');
  const canAccessProfile = Boolean(cfg.userManagementEnabled && currentUser);
  const [activeView, setActiveView] = useState<NavViewId>(() => {
    try {
      const v = new URLSearchParams(window.location.search).get('view') as NavViewId | null;
      if (v && VALID_VIEWS.includes(v)) {
        if (v === 'users' && !canAccessUsers) return 'overview';
        if (v === 'profile' && !canAccessProfile) return 'overview';
        return v;
      }
    } catch {
      // ignore
    }
    return 'overview';
  });
  const [mobileMenuOpen, setMobileMenuOpen] = useState(false);

  const handleUserUpdated = useCallback((updated: CurrentUserInfo) => {
    setCurrentUser(updated);
    if (window.__RUNTIMELENS_CONFIG__) {
      window.__RUNTIMELENS_CONFIG__.currentUser = updated;
    }
  }, []);

  const [filters, setFilters] = useState<GlobalFilterState>(() => {
    const defaultRange = getDefaultTimeRange();
    try {
      const sp = new URLSearchParams(window.location.search);
      const urlFrom = sp.get('from') || '';
      const urlTo = sp.get('to') || '';
      const urlRange = sp.get('range') || (urlFrom && urlTo ? 'custom' : defaultRange);
      return {
        range: urlRange,
        from: urlFrom,
        to: urlTo,
        service: sp.get('service') || '',
        env: sp.get('env') || '',
        instance: sp.get('instance') || '',
      };
    } catch {
      return {
        range: defaultRange,
        from: '',
        to: '',
        service: '',
        env: '',
        instance: '',
      };
    }
  });

  // Keep shareable URL query parameters in sync with active view, time range & facet filters
  useEffect(() => {
    try {
      const sp = new URLSearchParams();
      if (activeView !== 'overview') sp.set('view', activeView);
      if (filters.range === 'custom') {
        if (filters.from) sp.set('from', filters.from);
        if (filters.to) sp.set('to', filters.to);
      } else if (filters.range) {
        sp.set('range', filters.range);
      }
      if (filters.service) sp.set('service', filters.service);
      if (filters.env) sp.set('env', filters.env);
      if (filters.instance) sp.set('instance', filters.instance);
      const qs = sp.toString();
      const nextUrl = qs ? `${window.location.pathname}?${qs}` : window.location.pathname;
      window.history.replaceState(null, '', nextUrl);
    } catch {
      // ignore history errors in sandboxed iframes
    }
  }, [activeView, filters]);

  const [traceEndpointFilter, setTraceEndpointFilter] = useState('');
  const [refreshTick, setRefreshTick] = useState<number>(0);
  const [isRefreshing, setIsRefreshing] = useState(false);
  const [connectionState, setConnectionState] = useState<ConnectionState>('connecting');
  const prevConnRef = useRef<ConnectionState>('connecting');

  const [overview, setOverview] = useState<OverviewResponse | null>(null);
  const [overviewError, setOverviewError] = useState<string | null>(null);
  const [overviewLoading, setOverviewLoading] = useState(true);
  const [settings, setSettings] = useState<SettingsResponse | null>(null);
  const [settingsError, setSettingsError] = useState<string | null>(null);
  const [settingsLoading, setSettingsLoading] = useState(true);

  const [inspectTraceId, setInspectTraceId] = useState<string | null>(null);
  const [comparePair, setComparePair] = useState<[string, string] | null>(null);
  const [clearModalOpen, setClearModalOpen] = useState(false);
  const [toasts, setToasts] = useState<ToastItem[]>([]);

  const notify = useCallback((message: string, tone: 'ok' | 'error' | 'info' = 'info') => {
    const id = Date.now() + Math.floor(Math.random() * 1000);
    setToasts((prev) => [...prev, { id, message, tone }]);
    setTimeout(() => {
      setToasts((prev) => prev.filter((x) => x.id !== id));
    }, 3400);
  }, []);

  // Real-time global connectivity subscription + lightweight /api/health probe
  useEffect(() => {
    const unsub = subscribeConnectionState((next) => {
      const prev = prevConnRef.current;
      prevConnRef.current = next;
      setConnectionState(next);
      if (prev === 'disconnected' && next === 'connected') {
        setRefreshTick((n) => n + 1);
      }
    });

    const probe = () => {
      if (document.visibilityState === 'hidden') return;
      void checkBackendHealth();
    };

    const intervalId = window.setInterval(probe, 10_000);
    const onFocus = () => probe();
    const onOnline = () => probe();
    const onOffline = () => setConnectionState('disconnected');

    window.addEventListener('focus', onFocus);
    window.addEventListener('online', onOnline);
    window.addEventListener('offline', onOffline);

    return () => {
      unsub();
      window.clearInterval(intervalId);
      window.removeEventListener('focus', onFocus);
      window.removeEventListener('online', onOnline);
      window.removeEventListener('offline', onOffline);
    };
  }, []);

  // Load overview & settings (keeps sidebar alerts badge, dimensions, and auth user live)
  useEffect(() => {
    const ctrl = new AbortController();
    setIsRefreshing(true);
    setOverviewLoading((prev) => prev || !overview);
    setSettingsLoading((prev) => prev || !settings);

    const ovPromise = apiGet<OverviewResponse>('/api/overview', globalFilterParams(filters), ctrl.signal)
      .then((ov) => {
        setOverview(ov);
        setOverviewError(null);
      })
      .catch((err) => {
        if (!ctrl.signal.aborted && !isAbortError(err)) {
          setOverviewError(formatApiError(err, 'Failed to load overview'));
        }
      })
      .finally(() => {
        if (!ctrl.signal.aborted) setOverviewLoading(false);
      });

    const stPromise = apiGet<SettingsResponse>('/api/settings', undefined, ctrl.signal)
      .then((st) => {
        setSettings(st);
        setSettingsError(null);
      })
      .catch((err) => {
        if (!ctrl.signal.aborted && !isAbortError(err)) {
          setSettingsError(formatApiError(err, 'Failed to load settings'));
        }
      })
      .finally(() => {
        if (!ctrl.signal.aborted) setSettingsLoading(false);
      });

    Promise.all([ovPromise, stPromise]).finally(() => {
      if (!ctrl.signal.aborted) setIsRefreshing(false);
    });

    return () => ctrl.abort();
  }, [filters, refreshTick]);

  // Auto-refresh interval (paused cleanly when modal open or inspecting a completed past 2-date range)
  useEffect(() => {
    if (autoRefreshMs <= 0 || inspectTraceId || comparePair) return;
    if (filters.range === 'custom' && filters.to) {
      const toMs = new Date(filters.to).getTime();
      if (!Number.isNaN(toMs) && toMs < Date.now() - 15_000) return;
    }
    const id = setInterval(() => {
      setRefreshTick((n) => n + 1);
    }, autoRefreshMs);
    return () => clearInterval(id);
  }, [autoRefreshMs, inspectTraceId, comparePair, filters.range, filters.to]);

  const handleNavigate = (view: NavViewId, endpoint?: string) => {
    if (endpoint) setTraceEndpointFilter(endpoint);
    setActiveView(view);
  };

  const handleConfirmClearAll = async () => {
    setClearModalOpen(false);
    try {
      await apiMutate('POST', '/api/clear');
      notify(t('ClearedMsg'), 'info');
      setRefreshTick((n) => n + 1);
    } catch (e) {
      notify(e instanceof Error ? e.message : 'Clear failed', 'error');
    }
  };

  return (
    <div className="flex min-h-screen bg-surface-0 text-ink-primary">
      <Sidebar
        activeView={activeView}
        onSelectView={setActiveView}
        collapsed={sidebarCollapsed}
        onToggleCollapse={toggleSidebar}
        mobileOpen={mobileMenuOpen}
        onCloseMobile={() => setMobileMenuOpen(false)}
        activeAlerts={overview?.activeAlerts ?? 0}
        storageMode={overview?.runtime?.storageMode}
        currentUser={currentUser}
      />

      <div className="flex min-w-0 flex-1 flex-col">
        <TopBar
          activeView={activeView}
          filters={filters}
          onChangeFilters={setFilters}
          autoRefreshMs={autoRefreshMs}
          onChangeAutoRefreshMs={setAutoRefreshMs}
          isRefreshing={isRefreshing}
          onManualRefresh={() => setRefreshTick((n) => n + 1)}
          connectionState={connectionState}
          onOpenMobileMenu={() => setMobileMenuOpen(true)}
          authenticatedUser={settings?.security?.authenticatedUser}
          currentUser={currentUser}
        />

        {connectionState === 'disconnected' && (
          <div
            role="alert"
            className="border-b border-rose-500/35 bg-rose-500/10 px-4 py-2 lg:px-5"
          >
            <div className="mx-auto flex max-w-[1920px] flex-wrap items-center justify-between gap-2 text-xs">
              <div className="flex items-center gap-2 text-rose-700 dark:text-rose-300">
                <WifiOff className="h-3.5 w-3.5 shrink-0" />
                <span className="font-semibold">{t('OfflineBannerTitle')}</span>
                <span className="hidden sm:inline text-rose-700/80 dark:text-rose-300/80">
                  — {t('OfflineBannerDesc')}
                </span>
              </div>
              <button
                type="button"
                onClick={() => {
                  void checkBackendHealth();
                  setRefreshTick((n) => n + 1);
                }}
                className="rl-btn h-7 border-rose-500/40 bg-rose-500/15 px-2.5 text-[11px] font-semibold text-rose-700 dark:text-rose-200 hover:bg-rose-500/25"
              >
                <RefreshCw className="h-3 w-3" />
                {t('Retry')}
              </button>
            </div>
          </div>
        )}

        <GlobalFilterBar
          filters={filters}
          onChangeFilters={setFilters}
          overview={overview}
          currentUser={currentUser}
        />

        <main className="flex-1 p-4 lg:p-5 max-w-[1920px] w-full mx-auto">
          {activeView === 'overview' && (
            <OverviewView
              data={overview}
              loading={overviewLoading}
              error={overviewError}
              onRetry={() => setRefreshTick((n) => n + 1)}
              onInspectTrace={setInspectTraceId}
              onNavigate={handleNavigate}
            />
          )}

          {activeView === 'dashboards' && (
            <DashboardsView
              filters={filters}
              refreshTick={refreshTick}
              onInspectTrace={setInspectTraceId}
              onNotify={notify}
            />
          )}

          {activeView === 'traces' && (
            <TracesView
              filters={filters}
              initialEndpointFilter={traceEndpointFilter}
              onClearEndpointFilter={() => setTraceEndpointFilter('')}
              refreshTick={refreshTick}
              onInspectTrace={setInspectTraceId}
              onCompare={(a, b) => setComparePair([a, b])}
              onRequestClearAll={() => setClearModalOpen(true)}
              onNotify={notify}
            />
          )}

          {activeView === 'logs' && (
            <LogsView
              filters={filters}
              refreshTick={refreshTick}
              onInspectTrace={setInspectTraceId}
            />
          )}

          {activeView === 'apm' && (
            <ApmView
              filters={filters}
              refreshTick={refreshTick}
              onDrillDownEndpoint={(ep) => handleNavigate('traces', ep)}
            />
          )}

          {activeView === 'dependencies' && (
            <DependenciesView
              filters={filters}
              refreshTick={refreshTick}
              onInspectTrace={setInspectTraceId}
            />
          )}

          {activeView === 'metrics' && (
            <MetricsRuntimeView filters={filters} refreshTick={refreshTick} />
          )}

          {activeView === 'exceptions' && (
            <ExceptionsView
              filters={filters}
              refreshTick={refreshTick}
              onInspectTrace={setInspectTraceId}
            />
          )}

          {activeView === 'alerts' && (
            <AlertsView
              filters={filters}
              refreshTick={refreshTick}
              onInspectTrace={setInspectTraceId}
              onNotify={notify}
              onAlertsChanged={() => setRefreshTick((n) => n + 1)}
            />
          )}

          {activeView === 'users' && canAccessUsers && (
            <UsersAuditView
              filters={filters}
              refreshTick={refreshTick}
              onNotify={notify}
            />
          )}

          {activeView === 'profile' && canAccessProfile && currentUser && (
            <ProfileView
              currentUser={currentUser}
              onUserUpdated={handleUserUpdated}
              onNotify={notify}
            />
          )}

          {activeView === 'settings' && (
            <SettingsView
              settings={settings}
              loading={settingsLoading}
              error={settingsError}
              onRetry={() => setRefreshTick((n) => n + 1)}
              onRequestClearAll={() => setClearModalOpen(true)}
            />
          )}
        </main>
      </div>

      {/* Modals & Notifications */}
      <TraceInspectorModal
        traceId={inspectTraceId}
        onClose={() => setInspectTraceId(null)}
        onNotify={notify}
      />

      <CompareModal
        baseId={comparePair?.[0] ?? null}
        targetId={comparePair?.[1] ?? null}
        onClose={() => setComparePair(null)}
      />

      <ConfirmModal
        open={clearModalOpen}
        title={t('ClearAll')}
        message={t('ClearConfirm')}
        confirmLabel={t('ClearAll')}
        cancelLabel={t('Cancel')}
        danger
        onConfirm={handleConfirmClearAll}
        onCancel={() => setClearModalOpen(false)}
      />

      <ToastStack
        toasts={toasts}
        onDismiss={(id) => setToasts((prev) => prev.filter((x) => x.id !== id))}
      />
    </div>
  );
};

class DashboardErrorBoundary extends React.Component<
  { children: React.ReactNode },
  { hasError: boolean; message: string }
> {
  constructor(props: { children: React.ReactNode }) {
    super(props);
    this.state = { hasError: false, message: '' };
  }

  static getDerivedStateFromError(error: Error) {
    return { hasError: true, message: error?.message || 'Render error' };
  }

  render() {
    if (this.state.hasError) {
      return (
        <div className="flex min-h-screen items-center justify-center bg-surface-0 p-6">
          <div className="rl-panel max-w-md p-6 text-center space-y-3">
            <div className="text-sm font-semibold text-rose-600 dark:text-rose-400">
              RuntimeLens UI Error
            </div>
            <div className="font-mono text-xs text-ink-secondary break-words">{this.state.message}</div>
            <button
              type="button"
              className="rl-btn-primary"
              onClick={() => this.setState({ hasError: false, message: '' })}
            >
              Retry
            </button>
          </div>
        </div>
      );
    }
    return this.props.children;
  }
}

export const App: React.FC = () => {
  const cfg = getBootConfig();
  const isPublic = Boolean(cfg.publicMode && cfg.publicToken);
  const isLogin = Boolean(cfg.loginMode && cfg.userManagementEnabled && !isPublic);
  return (
    <AppPreferencesProvider>
      <DashboardErrorBoundary>
        {isPublic ? (
          <PublicDashboardView token={cfg.publicToken!} />
        ) : isLogin ? (
          <LoginView />
        ) : (
          <DashboardShell />
        )}
      </DashboardErrorBoundary>
    </AppPreferencesProvider>
  );
};

export default App;
