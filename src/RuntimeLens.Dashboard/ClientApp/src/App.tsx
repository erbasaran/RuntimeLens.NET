import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { AlertCircle, RefreshCw, WifiOff } from 'lucide-react';
import type { CurrentUserInfo, GlobalFilterState, NavViewId, StatusResponse } from './types';
import { apiMutate, apiUrl, formatApiError } from './lib/api';
import { getBootConfig, updateCurrentUser } from './lib/config';
import { connection, useConnectionState, useIsLoading } from './lib/connection';
import { AppPreferencesProvider, usePrefs } from './lib/i18n';
import { useRoute, type ViewParams } from './lib/router';
import { globalFilterParams, isLiveRange } from './lib/timeRange';
import { useQuery } from './lib/useQuery';
import type { ViewProps } from './views/viewProps';
import { AutoRefreshPicker } from './components/AutoRefreshPicker';
import { CompareModal } from './components/CompareModal';
import { GlobalFilterBar } from './components/GlobalFilterBar';
import { NAV_ITEMS, Sidebar } from './components/Sidebar';
import { TopBar } from './components/TopBar';
import { TraceInspector } from './components/TraceInspector';
import { ConfirmModal, type Notify, type ToastItem, ToastStack } from './components/UiPrimitives';
import { AlertsView } from './views/AlertsView';
import { ApmView } from './views/ApmView';
import { DashboardsView } from './views/DashboardsView';
import { DependenciesView } from './views/DependenciesView';
import { ExceptionsView } from './views/ExceptionsView';
import { LoginView } from './views/LoginView';
import { LogsView } from './views/LogsView';
import { MetricsRuntimeView } from './views/MetricsRuntimeView';
import { OverviewView } from './views/OverviewView';
import { ProfileView } from './views/ProfileView';
import { PublicDashboardView } from './views/PublicDashboardView';
import { SettingsView } from './views/SettingsView';
import { TopologyView } from './views/TopologyView';
import { TracesView } from './views/TracesView';
import { UsersAuditView } from './views/UsersAuditView';

const TOAST_MS = 4000;
const VIEWS_WITHOUT_FILTERS: NavViewId[] = ['profile', 'settings', 'users'];

const DashboardShell: React.FC = () => {
  const { t, autoRefreshMs, setAutoRefreshMs } = usePrefs();
  const [currentUser, setCurrentUser] = useState<CurrentUserInfo | null>(getBootConfig().currentUser ?? null);
  const role = currentUser?.role;

  const isAllowed = useCallback(
    (view: string): view is NavViewId => {
      if (!(view in NAV_ITEMS)) return false;
      const { userManagementEnabled } = getBootConfig();
      if (view === 'users') return Boolean(userManagementEnabled && role === 'Admin');
      return view !== 'profile' || Boolean(userManagementEnabled && role);
    },
    [role]
  );

  const { route, navigate, setFilters, setParams } = useRoute(isAllowed);
  const { view, filters, params } = route;
  const isLive = isLiveRange(filters);

  const [refreshKey, setRefreshKey] = useState(0);
  const refresh = useCallback(() => setRefreshKey((n) => n + 1), []);
  const connectionState = useConnectionState();
  const isLoading = useIsLoading();

  const [isMenuOpen, setIsMenuOpen] = useState(false);
  const [comparedSpans, setComparedSpans] = useState<[string, string] | null>(null);
  const [isClearOpen, setIsClearOpen] = useState(false);
  const [toasts, setToasts] = useState<ToastItem[]>([]);
  const nextToastId = useRef(1);

  const dismissToast = useCallback((id: number) => setToasts((items) => items.filter((item) => item.id !== id)), []);
  const notify = useCallback<Notify>(
    (message, tone = 'info') => {
      const id = nextToastId.current++;
      setToasts((items) => [...items.slice(-3), { id, message, tone }]);
      setTimeout(() => dismissToast(id), TOAST_MS);
    },
    [dismissToast]
  );

  useEffect(() => {
    const stop = connection.start(apiUrl('/api/health'));
    const unsubscribe = connection.onReconnect(refresh);
    return () => {
      unsubscribe();
      stop();
    };
  }, [refresh]);

  useEffect(() => {
    if (autoRefreshMs <= 0 || !isLive || connectionState === 'disconnected') return;
    const id = setInterval(() => {
      if (document.visibilityState === 'visible') refresh();
    }, autoRefreshMs);
    // A tab that was in the background shows current data right away.
    const onVisible = () => {
      if (document.visibilityState === 'visible') refresh();
    };
    document.addEventListener('visibilitychange', onVisible);
    return () => {
      clearInterval(id);
      document.removeEventListener('visibilitychange', onVisible);
    };
  }, [autoRefreshMs, isLive, connectionState, refresh]);

  useEffect(() => {
    document.title = `${t(NAV_ITEMS[view].labelKey)} · RuntimeLens`;
  }, [view, t]);

  const status = useQuery<StatusResponse>('/api/status', globalFilterParams(filters), refreshKey);

  const inspect = useCallback((spanId: string) => setParams({ trace: spanId }, true), [setParams]);
  const selectRange = useCallback(
    (from: number, to: number) => setFilters({ ...filters, range: 'custom', from: new Date(from).toISOString(), to: new Date(to).toISOString() }),
    [setFilters, filters]
  );
  const go = useCallback((next: NavViewId, nextParams?: ViewParams, change?: Partial<GlobalFilterState>) => navigate(next, nextParams, change), [navigate]);

  const clearTelemetry = async () => {
    setIsClearOpen(false);
    try {
      await apiMutate('POST', '/api/clear');
      notify(t('ClearedMsg'), 'ok');
      refresh();
    } catch (error) {
      notify(formatApiError(error, t('RequestFailed')), 'error');
    }
  };

  const viewProps: ViewProps = useMemo(
    () => ({ filters, refreshKey, params, setParams, navigate: go, inspect, selectRange, notify, refresh }),
    [filters, refreshKey, params, setParams, go, inspect, selectRange, notify, refresh]
  );

  const renderView = () => {
    switch (view) {
      case 'topology':
        return <TopologyView {...viewProps} />;
      case 'dashboards':
        return <DashboardsView {...viewProps} />;
      case 'traces':
        return <TracesView {...viewProps} categories={status.data?.dimensions.categories ?? []} onCompare={(a, b) => setComparedSpans([a, b])} />;
      case 'logs':
        return <LogsView {...viewProps} />;
      case 'apm':
        return <ApmView {...viewProps} />;
      case 'dependencies':
        return <DependenciesView {...viewProps} />;
      case 'metrics':
        return <MetricsRuntimeView {...viewProps} />;
      case 'exceptions':
        return <ExceptionsView {...viewProps} />;
      case 'alerts':
        return <AlertsView {...viewProps} />;
      case 'users':
        return <UsersAuditView {...viewProps} />;
      case 'profile':
        return currentUser ? (
          <ProfileView
            currentUser={currentUser}
            onUserUpdated={(user) => {
              setCurrentUser(user);
              updateCurrentUser(user);
            }}
            onNotify={notify}
          />
        ) : null;
      case 'settings':
        return <SettingsView refreshKey={refreshKey} onClear={() => setIsClearOpen(true)} />;
      default:
        return <OverviewView {...viewProps} />;
    }
  };

  return (
    <div className="flex min-h-screen bg-surface-0 text-ink-primary">
      <Sidebar activeView={view} onSelect={(next) => navigate(next)} isAllowed={isAllowed} mobileOpen={isMenuOpen} onCloseMobile={() => setIsMenuOpen(false)} status={status.data} currentUser={currentUser} />

      <div className="flex min-w-0 flex-1 flex-col">
        <TopBar activeView={view} isLive={isLive && autoRefreshMs > 0} onOpenMenu={() => setIsMenuOpen(true)} currentUser={currentUser} />
        {!VIEWS_WITHOUT_FILTERS.includes(view) && (
          <GlobalFilterBar filters={filters} onChange={setFilters} dimensions={status.data?.dimensions ?? null}>
            <AutoRefreshPicker valueMs={autoRefreshMs} isPaused={!isLive} isRefreshing={isLoading} onChange={setAutoRefreshMs} onRefresh={refresh} />
          </GlobalFilterBar>
        )}

        <main className="w-full flex-1 p-4 lg:p-6">
          <DashboardErrorBoundary key={view}>{renderView()}</DashboardErrorBoundary>
        </main>
      </div>

      {connectionState === 'disconnected' && <OfflineNotice />}
      <TraceInspector spanId={params.trace ?? ''} onClose={() => setParams({ trace: '' })} navigate={go} notify={notify} />
      <CompareModal pair={comparedSpans} onClose={() => setComparedSpans(null)} onInspect={inspect} />
      <ConfirmModal
        open={isClearOpen}
        title={t('ClearAll')}
        message={t('ClearConfirm')}
        confirmLabel={t('ClearAll')}
        cancelLabel={t('Cancel')}
        danger
        onConfirm={() => void clearTelemetry()}
        onCancel={() => setIsClearOpen(false)}
      />
      <ToastStack toasts={toasts} onDismiss={dismissToast} />
    </div>
  );
};

/** Floats above the page, so losing the connection does not move the content. */
const OfflineNotice: React.FC = () => {
  const { t } = usePrefs();
  const [isChecking, setIsChecking] = useState(false);
  const check = async () => {
    setIsChecking(true);
    await connection.probe();
    setIsChecking(false);
  };
  return (
    <div role="alert" className="rl-popover-in fixed inset-x-4 bottom-4 z-[65] mx-auto flex max-w-xl items-center gap-3 rounded-xl border border-crit/40 bg-surface-1 px-4 py-3 shadow-elevated">
      <WifiOff className="h-4 w-4 shrink-0 text-crit-ink" />
      <div className="min-w-0 flex-1 text-xs">
        <div className="font-semibold text-ink-primary">{t('OfflineBannerTitle')}</div>
        <div className="mt-0.5 text-ink-secondary">{t('OfflineBannerDesc')}</div>
      </div>
      <button type="button" onClick={() => void check()} disabled={isChecking} className="rl-btn">
        <RefreshCw className={`h-3.5 w-3.5 ${isChecking ? 'animate-spin' : ''}`} />
        {t('Retry')}
      </button>
    </div>
  );
};

const RenderFailure: React.FC<{ message: string; onRetry: () => void }> = ({ message, onRetry }) => {
  const { t } = usePrefs();
  return (
    <div role="alert" className="rl-panel mx-auto mt-10 flex max-w-lg flex-col items-center gap-3 p-8 text-center">
      <AlertCircle className="h-6 w-6 text-crit-ink" />
      <div className="text-sm font-semibold text-ink-primary">{t('UnexpectedError')}</div>
      <div className="max-w-full font-mono text-2xs break-words text-ink-muted">{message}</div>
      <button type="button" className="rl-btn-primary" onClick={onRetry}>
        {t('Retry')}
      </button>
    </div>
  );
};

/** An error in one view must not take down navigation and the other views. */
class DashboardErrorBoundary extends React.Component<{ children: React.ReactNode }, { message: string | null }> {
  state = { message: null as string | null };

  static getDerivedStateFromError(error: unknown) {
    return { message: error instanceof Error ? error.message : String(error) };
  }

  render() {
    return this.state.message === null ? this.props.children : <RenderFailure message={this.state.message} onRetry={() => this.setState({ message: null })} />;
  }
}

const Root: React.FC = () => {
  const { publicMode, publicToken, loginMode, userManagementEnabled } = getBootConfig();
  if (publicMode && publicToken) return <PublicDashboardView token={publicToken} />;
  if (loginMode && userManagementEnabled) return <LoginView />;
  return <DashboardShell />;
};

export const App: React.FC = () => (
  <AppPreferencesProvider>
    <DashboardErrorBoundary>
      <Root />
    </DashboardErrorBoundary>
  </AppPreferencesProvider>
);

export default App;
