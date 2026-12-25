import React from 'react';
import {
  Bell,
  Bug,
  Cable,
  ChevronRight,
  FileText,
  Gauge,
  GitBranch,
  Globe,
  LayoutDashboard,
  LayoutGrid,
  type LucideIcon,
  PanelLeftClose,
  PanelLeftOpen,
  Settings,
  Users,
  Waypoints,
  X,
} from 'lucide-react';
import type { CurrentUserInfo, NavViewId, StatusResponse } from '../types';
import { getBootConfig } from '../lib/config';
import { usePrefs } from '../lib/i18n';
import { useDialog } from './UiPrimitives';

export const NAV_ITEMS: Record<NavViewId, { labelKey: string; icon: LucideIcon }> = {
  overview: { labelKey: 'NavOverview', icon: LayoutDashboard },
  topology: { labelKey: 'NavTopology', icon: Waypoints },
  dashboards: { labelKey: 'NavDashboards', icon: LayoutGrid },
  traces: { labelKey: 'NavTraces', icon: GitBranch },
  logs: { labelKey: 'NavLogs', icon: FileText },
  apm: { labelKey: 'NavApm', icon: Globe },
  dependencies: { labelKey: 'NavDependencies', icon: Cable },
  metrics: { labelKey: 'NavMetrics', icon: Gauge },
  exceptions: { labelKey: 'NavExceptions', icon: Bug },
  alerts: { labelKey: 'NavAlerts', icon: Bell },
  users: { labelKey: 'NavUsers', icon: Users },
  profile: { labelKey: 'NavProfile', icon: Users },
  settings: { labelKey: 'NavSettings', icon: Settings },
};

const GROUPS: Array<{ titleKey: string; items: NavViewId[] }> = [
  { titleKey: 'GroupMonitor', items: ['overview', 'topology', 'dashboards'] },
  { titleKey: 'GroupInspect', items: ['traces', 'logs', 'apm', 'dependencies', 'metrics', 'exceptions'] },
  { titleKey: 'GroupSystem', items: ['alerts', 'users', 'settings'] },
];

interface SidebarProps {
  activeView: NavViewId;
  onSelect: (view: NavViewId) => void;
  isAllowed: (view: string) => boolean;
  mobileOpen: boolean;
  onCloseMobile: () => void;
  status: StatusResponse | null;
  currentUser: CurrentUserInfo | null;
}

function getInitials(name: string): string {
  const parts = name.trim().split(/\s+/).filter(Boolean);
  return (parts.length > 1 ? parts[0][0] + parts[parts.length - 1][0] : name.trim().slice(0, 2)).toUpperCase();
}

export const Sidebar: React.FC<SidebarProps> = ({ activeView, onSelect, isAllowed, mobileOpen, onCloseMobile, status, currentUser }) => {
  const { t, dir, sidebarCollapsed, toggleSidebar } = usePrefs();
  const dialog = useDialog(mobileOpen, onCloseMobile);
  const config = getBootConfig();

  const select = (view: NavViewId) => {
    onSelect(view);
    onCloseMobile();
  };

  const renderContent = (isCompact: boolean, isDrawer: boolean) => (
    <div className="flex h-full flex-col border-e border-borderc-subtle bg-surface-1 select-none">
      <div className={`flex h-14 shrink-0 items-center border-b border-borderc-subtle ${isCompact ? 'justify-center px-2' : 'justify-between gap-2 px-4'}`}>
        <button type="button" onClick={() => select('overview')} className="flex min-w-0 items-center gap-2.5 rounded-lg text-start" title="RuntimeLens">
          <img src={config.iconUrl} alt="" className="h-8 w-8 shrink-0 object-contain" draggable={false} />
          {!isCompact && (
            <span className="min-w-0">
              <span className="block truncate text-sm font-semibold tracking-tight text-ink-primary">RuntimeLens</span>
              <span className="block truncate text-2xs text-ink-muted">{t('BrandSubtitle')}</span>
            </span>
          )}
        </button>
        {isDrawer && (
          <button type="button" onClick={onCloseMobile} className="rounded-lg p-1.5 text-ink-muted hover:bg-surface-2 hover:text-ink-primary" aria-label={t('Close')}>
            <X className="h-4 w-4" />
          </button>
        )}
      </div>

      <nav className="flex-1 space-y-5 overflow-x-hidden overflow-y-auto px-2.5 py-4" aria-label={t('MainNavigation')}>
        {GROUPS.map((group, index) => (
          <div key={group.titleKey}>
            {isCompact ? index > 0 && <div className="mx-2 mb-3 h-px bg-borderc-subtle" /> : <div className="mb-1.5 px-2.5 text-2xs font-medium text-ink-muted">{t(group.titleKey)}</div>}
            <ul className="space-y-0.5">
              {group.items.filter(isAllowed).map((id) => {
                const { labelKey, icon: Icon } = NAV_ITEMS[id];
                const isActive = activeView === id;
                const badge = id === 'alerts' ? (status?.activeAlerts ?? 0) : 0;
                return (
                  <li key={id}>
                    <button
                      type="button"
                      onClick={() => select(id)}
                      aria-current={isActive ? 'page' : undefined}
                      title={isCompact ? t(labelKey) : undefined}
                      aria-label={isCompact ? t(labelKey) : undefined}
                      className={`relative flex h-9 w-full items-center rounded-lg text-[0.8125rem] font-medium transition-colors ${isCompact ? 'justify-center' : 'gap-3 px-2.5'} ${
                        isActive ? 'bg-brand-soft text-brand' : 'text-ink-secondary hover:bg-surface-2 hover:text-ink-primary'
                      }`}
                    >
                      <Icon className="h-4 w-4 shrink-0" />
                      {!isCompact && <span className="min-w-0 flex-1 truncate text-start">{t(labelKey)}</span>}
                      {badge > 0 && (
                        <span
                          title={t('ActiveAlerts')}
                          className={`inline-flex items-center justify-center rounded-full bg-crit font-semibold text-white tabular-nums ${isCompact ? 'absolute end-1.5 top-0.5 h-4 min-w-4 px-1 text-[0.5625rem]' : 'h-4.5 min-w-4.5 px-1.5 text-[0.625rem]'}`}
                        >
                          {badge > 99 ? '99+' : badge}
                        </span>
                      )}
                    </button>
                  </li>
                );
              })}
            </ul>
          </div>
        ))}
      </nav>

      <div className="shrink-0 space-y-2 border-t border-borderc-subtle p-2.5">
        {config.userManagementEnabled && currentUser && (
          <button
            type="button"
            onClick={() => select('profile')}
            title={t('NavProfile')}
            className={`flex w-full items-center rounded-lg text-start transition-colors ${isCompact ? 'justify-center p-1' : 'gap-2.5 p-2'} ${activeView === 'profile' ? 'bg-brand-soft' : 'hover:bg-surface-2'}`}
          >
            <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-full bg-brand-soft text-2xs font-semibold text-brand">{getInitials(currentUser.displayName || currentUser.username)}</span>
            {!isCompact && (
              <>
                <span className="min-w-0 flex-1">
                  <span className="block truncate text-xs font-semibold text-ink-primary">{currentUser.displayName || currentUser.username}</span>
                  <span className="block truncate text-2xs text-ink-muted">{t(`Role${currentUser.role}`, currentUser.role)}</span>
                </span>
                <ChevronRight className="h-3.5 w-3.5 shrink-0 text-ink-muted rtl:rotate-180" />
              </>
            )}
          </button>
        )}
        <div className={`flex items-center gap-2 ${isCompact ? 'justify-center' : 'justify-between ps-2'}`}>
          {!isCompact && (
            <span className="min-w-0 truncate text-2xs text-ink-muted" title={status ? `${t('Storage')}: ${status.storageMode}` : undefined}>
              {status ? `v${status.version} · ${status.storageMode}` : ''}
            </span>
          )}
          {!isDrawer && (
            <button
              type="button"
              onClick={toggleSidebar}
              title={t(isCompact ? 'ExpandSidebar' : 'CollapseSidebar')}
              aria-label={t(isCompact ? 'ExpandSidebar' : 'CollapseSidebar')}
              className="inline-flex h-8 w-8 shrink-0 items-center justify-center rounded-lg text-ink-muted transition-colors hover:bg-surface-2 hover:text-ink-primary"
            >
              {isCompact === (dir === 'ltr') ? <PanelLeftOpen className="h-4 w-4" /> : <PanelLeftClose className="h-4 w-4" />}
            </button>
          )}
        </div>
      </div>
    </div>
  );

  return (
    <>
      <aside className={`hidden shrink-0 transition-[width] duration-200 ease-out lg:block ${sidebarCollapsed ? 'w-16' : 'w-60'}`}>
        <div className="sticky top-0 h-screen">{renderContent(sidebarCollapsed, false)}</div>
      </aside>
      {mobileOpen && (
        <div className="fixed inset-0 z-[60] flex lg:hidden">
          <div className="fixed inset-0 bg-black/60" onClick={onCloseMobile} />
          <div {...dialog} aria-label={t('MainNavigation')} className="relative z-10 h-full w-64 max-w-[85vw] shadow-elevated focus:outline-none">
            {renderContent(false, true)}
          </div>
        </div>
      )}
    </>
  );
};
