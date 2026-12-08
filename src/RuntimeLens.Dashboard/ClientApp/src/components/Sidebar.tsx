import React from 'react';
import {
  Activity,
  AlertTriangle,
  Bell,
  ChevronRight,
  Cpu,
  FileText,
  GitBranch,
  Globe,
  LayoutDashboard,
  LayoutGrid,
  Network,
  PanelLeftClose,
  PanelLeftOpen,
  Settings,
  Users,
  X,
} from 'lucide-react';
import type { CurrentUserInfo, NavViewId } from '../types';
import { getBootConfig } from '../lib/api';
import { usePrefs } from '../lib/i18n';

interface SidebarProps {
  activeView: NavViewId;
  onSelectView: (v: NavViewId) => void;
  collapsed: boolean;
  onToggleCollapse: () => void;
  mobileOpen: boolean;
  onCloseMobile: () => void;
  activeAlerts: number;
  storageMode?: string;
  currentUser?: CurrentUserInfo | null;
}

interface NavItemDef {
  id: NavViewId;
  labelKey: string;
  icon: React.FC<{ className?: string }>;
  badge?: number;
}

export const Sidebar: React.FC<SidebarProps> = ({
  activeView,
  onSelectView,
  collapsed,
  onToggleCollapse,
  mobileOpen,
  onCloseMobile,
  activeAlerts,
  storageMode,
  currentUser,
}) => {
  const { t, dir } = usePrefs();
  const cfg = getBootConfig();
  const resolvedUser = currentUser ?? cfg.currentUser ?? null;

  const showUsersNav = Boolean(cfg.userManagementEnabled && resolvedUser?.role === 'Admin');
  const showProfileCard = Boolean(cfg.userManagementEnabled && resolvedUser);

  const userInitials = (() => {
    const src = (resolvedUser?.displayName || resolvedUser?.username || '?').trim();
    const parts = src.split(/\s+/).filter(Boolean);
    if (parts.length >= 2) return (parts[0][0] + parts[parts.length - 1][0]).toUpperCase();
    return src.slice(0, 2).toUpperCase();
  })();

  const groups: Array<{ titleKey: string; items: NavItemDef[] }> = [
    {
      titleKey: 'GroupMonitor',
      items: [
        { id: 'overview', labelKey: 'NavOverview', icon: LayoutDashboard },
        { id: 'dashboards', labelKey: 'NavDashboards', icon: LayoutGrid },
        { id: 'logs', labelKey: 'NavLogs', icon: FileText },
        { id: 'traces', labelKey: 'NavTraces', icon: GitBranch },
      ],
    },
    {
      titleKey: 'GroupInspect',
      items: [
        { id: 'apm', labelKey: 'NavApm', icon: Globe },
        { id: 'dependencies', labelKey: 'NavDependencies', icon: Network },
        { id: 'metrics', labelKey: 'NavMetrics', icon: Cpu },
        { id: 'exceptions', labelKey: 'NavExceptions', icon: AlertTriangle },
      ],
    },
    {
      titleKey: 'GroupSystem',
      items: [
        { id: 'alerts', labelKey: 'NavAlerts', icon: Bell, badge: activeAlerts },
        ...(showUsersNav ? [{ id: 'users' as NavViewId, labelKey: 'NavUsers', icon: Users }] : []),
        { id: 'settings', labelKey: 'NavSettings', icon: Settings },
      ],
    },
  ];

  const renderContent = (isCompact: boolean) => (
    <div className="flex h-full flex-col bg-surface-1 border-e border-borderc-subtle select-none">
      {/* Brand Header with icon.png & Top Collapse Toggle */}
      <div
        className={`flex h-14 shrink-0 items-center border-b border-borderc-subtle ${isCompact ? 'justify-center px-2' : 'justify-between gap-2 px-3.5'
          }`}
      >
        <button
          type="button"
          onClick={() => {
            onSelectView('overview');
            onCloseMobile();
          }}
          className="flex min-w-0 items-center gap-2.5 text-start focus:outline-none group"
          title="RuntimeLens"
        >
          <div className="relative flex h-9 w-9 shrink-0 items-center justify-center rounded-xl bg-surface-2 border border-borderc-strong shadow-sm overflow-hidden group-hover:border-brand/60 transition-colors">
            <img
              src={cfg.iconUrl}
              alt="RuntimeLens"
              className="h-7 w-7 object-contain"
              draggable={false}
            />
          </div>
          {!isCompact && (
            <div className="min-w-0">
              <div className="flex items-center gap-1.5">
                <span className="truncate text-sm font-bold tracking-tight text-ink-primary">
                  RuntimeLens
                </span>
                <span className="rounded bg-brand-soft px-1.5 py-0.5 text-[10px] font-semibold text-brand">
                  v2.0
                </span>
              </div>
              <div className="truncate text-[10px] font-medium text-ink-muted">
                {t('BrandSubtitle')}
              </div>
            </div>
          )}
        </button>

        {!isCompact && !mobileOpen && (
          <button
            type="button"
            onClick={onToggleCollapse}
            title={t('CollapseSidebar')}
            aria-label={t('CollapseSidebar')}
            className="hidden lg:inline-flex h-7 w-7 shrink-0 items-center justify-center rounded-lg text-ink-muted hover:bg-surface-2 hover:text-ink-primary transition-colors"
          >
            <PanelLeftClose className={`h-4 w-4 ${dir === 'rtl' ? 'rotate-180' : ''}`} />
          </button>
        )}

        {mobileOpen && (
          <button
            type="button"
            onClick={onCloseMobile}
            className="lg:hidden rounded-lg p-1.5 text-ink-muted hover:bg-surface-2 hover:text-ink-primary"
            aria-label={t('Close')}
          >
            <X className="h-4 w-4" />
          </button>
        )}
      </div>

      {/* Top Expand Button when sidebar is collapsed */}
      {isCompact && (
        <div className="hidden lg:flex justify-center border-b border-borderc-subtle py-2">
          <button
            type="button"
            onClick={onToggleCollapse}
            title={t('ExpandSidebar')}
            aria-label={t('ExpandSidebar')}
            className="inline-flex h-8 w-8 items-center justify-center rounded-lg text-ink-muted hover:bg-surface-2 hover:text-ink-primary transition-colors"
          >
            <PanelLeftOpen className={`h-4 w-4 ${dir === 'rtl' ? 'rotate-180' : ''}`} />
          </button>
        </div>
      )}

      {/* Navigation Groups */}
      <nav className="flex-1 overflow-y-auto px-2.5 py-3 space-y-4">
        {groups.map((grp) => (
          <div key={grp.titleKey}>
            {!isCompact ? (
              <div className="mb-1.5 px-2.5 text-[10px] font-semibold uppercase tracking-widest text-ink-muted">
                {t(grp.titleKey)}
              </div>
            ) : (
              <div className="my-2 mx-2 h-px bg-borderc-subtle" />
            )}
            <div className="space-y-0.5">
              {grp.items.map((item) => {
                const Icon = item.icon;
                const isActive = activeView === item.id;
                const label = t(item.labelKey);
                return (
                  <button
                    key={item.id}
                    type="button"
                    onClick={() => {
                      onSelectView(item.id);
                      onCloseMobile();
                    }}
                    title={isCompact ? label : undefined}
                    className={`group relative flex w-full items-center rounded-lg text-xs font-medium transition-all ${isCompact ? 'justify-center px-0 py-2.5' : 'gap-2.5 px-2.5 py-2'
                      } ${isActive
                        ? 'bg-brand-soft text-brand font-semibold'
                        : 'text-ink-secondary hover:bg-surface-2 hover:text-ink-primary'
                      }`}
                  >
                    {isActive && (
                      <span className="absolute start-0 top-1.5 bottom-1.5 w-[3px] rounded-full bg-brand" />
                    )}
                    <Icon
                      className={`h-4 w-4 shrink-0 transition-colors ${isActive ? 'text-brand' : 'text-ink-muted group-hover:text-ink-primary'
                        }`}
                    />
                    {!isCompact && <span className="truncate flex-1 text-start">{label}</span>}
                    {item.badge !== undefined && item.badge > 0 && (
                      <span
                        className={`${isCompact
                          ? 'absolute top-1 end-1.5 min-w-[16px] h-4 px-1 text-[9px]'
                          : 'min-w-[18px] h-[18px] px-1.5 text-[10px]'
                          } inline-flex items-center justify-center rounded-full bg-rose-500 font-bold tabular-nums text-white shadow-sm`}
                      >
                        {item.badge > 99 ? '99+' : item.badge}
                      </span>
                    )}
                  </button>
                );
              })}
            </div>
          </div>
        ))}
      </nav>

      {/* Footer: Profile Card (when authenticated) & Storage Status */}
      <div className="shrink-0 border-t border-borderc-subtle p-2.5 space-y-2">
        {showProfileCard && resolvedUser && (
          <button
            type="button"
            onClick={() => {
              onSelectView('profile');
              onCloseMobile();
            }}
            title={
              isCompact
                ? `${resolvedUser.displayName || resolvedUser.username} — ${t('NavProfile')}`
                : t('NavProfile')
            }
            className={`group flex w-full items-center rounded-xl border text-start transition-all ${isCompact ? 'justify-center p-1.5' : 'gap-2.5 px-2.5 py-2'
              } ${activeView === 'profile'
                ? 'border-brand/50 bg-brand-soft shadow-sm'
                : 'border-borderc-subtle bg-surface-2/80 hover:border-borderc-strong hover:bg-surface-3/80'
              }`}
          >
            <div className="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg border border-brand/30 bg-brand/15 text-[11px] font-bold text-brand">
              {userInitials}
            </div>
            {!isCompact && (
              <>
                <div className="min-w-0 flex-1">
                  <div className="truncate text-xs font-semibold text-ink-primary">
                    {resolvedUser.displayName || resolvedUser.username}
                  </div>
                  <div className="truncate text-[10px] text-ink-muted">
                    @{resolvedUser.username} · {resolvedUser.isRoot ? t('RootBadge') : resolvedUser.role}
                  </div>
                </div>
                <ChevronRight
                  className={`h-3.5 w-3.5 shrink-0 text-ink-muted group-hover:text-ink-primary transition-transform ${dir === 'rtl' ? 'rotate-180' : ''
                    }`}
                />
              </>
            )}
          </button>
        )}
        {!isCompact && storageMode && (
          <div className="flex items-center justify-between rounded-lg bg-surface-2/80 border border-borderc-subtle px-2.5 py-1.5 text-[11px]">
            <span className="flex items-center gap-1.5 text-ink-muted">
              <Activity className="h-3.5 w-3.5 text-emerald-600 dark:text-emerald-400" />
              {t('Storage')}
            </span>
            <span className="font-mono text-[10px] font-semibold text-ink-primary truncate max-w-[110px]">
              {storageMode}
            </span>
          </div>
        )}
      </div>
    </div>
  );

  return (
    <>
      {/* Desktop collapsible rail */}
      <aside
        className={`hidden lg:block shrink-0 transition-[width] duration-200 ease-out ${collapsed ? 'w-[68px]' : 'w-[248px]'
          }`}
      >
        <div className="sticky top-0 h-screen">{renderContent(collapsed)}</div>
      </aside>

      {/* Mobile slide-over drawer */}
      {mobileOpen && (
        <div className="fixed inset-0 z-50 flex lg:hidden">
          <div
            className="fixed inset-0 bg-black/60 backdrop-blur-sm"
            onClick={onCloseMobile}
          />
          <div className="relative z-10 h-full w-[264px] max-w-[85vw] shadow-elevated">
            {renderContent(false)}
          </div>
        </div>
      )}
    </>
  );
};
