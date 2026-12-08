import React, { useMemo, useState } from 'react';
import {
  Globe,
  Lock,
  LogOut,
  Menu,
  Moon,
  RefreshCw,
  Sun,
} from 'lucide-react';
import type { CurrentUserInfo, GlobalFilterState, NavViewId } from '../types';
import { apiMutate, type ConnectionState, getBootConfig } from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { AutoRefreshPicker } from './AutoRefreshPicker';
import { SelectDropdown } from './SelectDropdown';
import { TimeRangePicker } from './TimeRangePicker';

interface TopBarProps {
  activeView: NavViewId;
  filters: GlobalFilterState;
  onChangeFilters: (next: GlobalFilterState) => void;
  autoRefreshMs: number;
  onChangeAutoRefreshMs: (ms: number) => void;
  isRefreshing: boolean;
  onManualRefresh: () => void;
  connectionState: ConnectionState;
  onOpenMobileMenu: () => void;
  authenticatedUser?: string;
  currentUser?: CurrentUserInfo | null;
}

const VIEW_TITLE_KEYS: Record<NavViewId, string> = {
  overview: 'NavOverview',
  dashboards: 'NavDashboards',
  logs: 'NavLogs',
  traces: 'NavTraces',
  apm: 'NavApm',
  dependencies: 'NavDependencies',
  metrics: 'NavMetrics',
  exceptions: 'NavExceptions',
  alerts: 'NavAlerts',
  users: 'NavUsers',
  profile: 'NavProfile',
  settings: 'NavSettings',
};

export const TopBar: React.FC<TopBarProps> = ({
  activeView,
  filters,
  onChangeFilters,
  autoRefreshMs,
  onChangeAutoRefreshMs,
  isRefreshing,
  onManualRefresh,
  connectionState,
  onOpenMobileMenu,
  authenticatedUser,
  currentUser,
}) => {
  const { t, lang, setLang, theme, toggleTheme, supportedLanguages } = usePrefs();
  const cfg = getBootConfig();
  const resolvedUser = currentUser ?? cfg.currentUser ?? null;
  const [loggingOut, setLoggingOut] = useState(false);

  const handleLogout = async () => {
    if (loggingOut) return;
    setLoggingOut(true);
    try {
      await apiMutate('POST', '/api/auth/logout');
    } catch {
      // ignore network errors and force reload to login page
    } finally {
      window.location.reload();
    }
  };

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

  return (
    <header className="sticky top-0 z-30 border-b border-borderc-subtle bg-surface-1/90 backdrop-blur-md">
      <div className="mx-auto flex min-h-[55px] w-full max-w-[1920px] flex-wrap items-center justify-between gap-2 px-4 py-2 lg:px-5">
        {/* Left: Mobile Trigger + Title + Status */}
        <div className="flex items-center gap-2.5 min-w-0">
          <button
            type="button"
            onClick={onOpenMobileMenu}
            className="lg:hidden rl-btn h-8 w-8 px-0"
            aria-label="Menu"
          >
            <Menu className="h-4 w-4" />
          </button>

          <h1 className="truncate text-sm sm:text-base font-semibold tracking-tight text-ink-primary">
            {t(VIEW_TITLE_KEYS[activeView])}
          </h1>

          {(() => {
            const isLivePolling = connectionState === 'connected' && autoRefreshMs > 0;
            const badgeStyle =
              connectionState === 'connected'
                ? 'border-emerald-500/30 bg-emerald-500/10 text-emerald-700 dark:text-emerald-400'
                : connectionState === 'connecting'
                  ? 'border-amber-500/30 bg-amber-500/10 text-amber-700 dark:text-amber-400'
                  : 'border-rose-500/35 bg-rose-500/12 text-rose-700 dark:text-rose-400';
            const dotStyle =
              connectionState === 'connected'
                ? `bg-emerald-500 dark:bg-emerald-400 ${isLivePolling ? 'rl-live-dot' : ''}`
                : connectionState === 'connecting'
                  ? 'bg-amber-500 dark:bg-amber-400 rl-live-dot'
                  : 'bg-rose-500 dark:bg-rose-400';
            const label =
              connectionState === 'connected'
                ? isLivePolling
                  ? t('LiveConnected')
                  : t('ConnectedStatus')
                : connectionState === 'connecting'
                  ? t('Connecting')
                  : t('Disconnected');
            return (
              <span
                className={`inline-flex shrink-0 items-center gap-1.5 whitespace-nowrap rounded-full border px-2 py-0.5 text-[11px] font-medium ${badgeStyle}`}
              >
                <span className={`h-1.5 w-1.5 rounded-full ${dotStyle}`} />
                {label}
              </span>
            );
          })()}

          {!cfg.userManagementEnabled && cfg.basicAuthEnabled ? (
            <span
              className="hidden sm:inline-flex shrink-0 items-center gap-1 whitespace-nowrap rounded-full border border-amber-500/30 bg-amber-500/10 px-2 py-0.5 text-[11px] font-medium text-amber-700 dark:text-amber-400"
              title={t('BasicAuthActive')}
            >
              <Lock className="h-3 w-3" />
              {authenticatedUser || 'Basic Auth'}
            </span>
          ) : null}
        </div>

        {/* Right: Kibana TimeRangePicker, Auto-Refresh, 5-Language Switcher, Theme */}
        <div className="flex flex-wrap items-center gap-2">
          <TimeRangePicker filters={filters} onChangeFilters={onChangeFilters} />

          {/* Auto-Refresh (Default Off + 1m + Custom Minutes/Hours) & Manual Refresh */}
          <div className="flex items-center gap-1.5">
            <AutoRefreshPicker valueMs={autoRefreshMs} onChangeMs={onChangeAutoRefreshMs} />
            <button
              type="button"
              onClick={onManualRefresh}
              title={t('Refresh')}
              className="rl-btn h-8 w-8 px-0"
            >
              <RefreshCw className={`h-3.5 w-3.5 ${isRefreshing ? 'animate-spin text-brand' : ''}`} />
            </button>
          </div>

          {/* 5-Language Switcher (EN / TR / DE / FR / AR RTL) */}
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

          {/* Dark / Light Theme Switch */}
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

          {/* Sign Out Button (only when persistent user session auth is active) */}
          {cfg.userManagementEnabled && resolvedUser && (
            <button
              type="button"
              onClick={handleLogout}
              disabled={loggingOut}
              title={t('SignOut')}
              className="rl-btn h-8 w-8 px-0 text-ink-secondary hover:text-rose-500 hover:border-rose-500/40"
              aria-label={t('SignOut')}
            >
              <LogOut className="h-3.5 w-3.5" />
            </button>
          )}
        </div>
      </div>
    </header>
  );
};
