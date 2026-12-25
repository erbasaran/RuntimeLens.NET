import React, { useState } from 'react';
import { Languages, Lock, LogOut, Menu, Moon, Sun } from 'lucide-react';
import type { CurrentUserInfo, NavViewId } from '../types';
import { apiMutate } from '../lib/api';
import { getBootConfig } from '../lib/config';
import { type ConnectionState, useConnectionState } from '../lib/connection';
import { usePrefs } from '../lib/i18n';
import { SelectDropdown } from './SelectDropdown';
import { NAV_ITEMS } from './Sidebar';

const CONNECTION_STYLES: Record<ConnectionState, { labelKey: string; dot: string; ink: string }> = {
  connected: { labelKey: 'ConnectedStatus', dot: 'bg-ok', ink: 'text-ok-ink' },
  connecting: { labelKey: 'Connecting', dot: 'bg-warn rl-live-dot', ink: 'text-warn-ink' },
  disconnected: { labelKey: 'Disconnected', dot: 'bg-crit', ink: 'text-crit-ink' },
};

export const ConnectionBadge: React.FC<{ isLive?: boolean }> = ({ isLive = false }) => {
  const { t } = usePrefs();
  const state = useConnectionState();
  const { labelKey, dot, ink } = CONNECTION_STYLES[state];
  const shows = state === 'connected' && isLive;
  return (
    <span role="status" className={`inline-flex shrink-0 items-center gap-1.5 text-2xs font-medium whitespace-nowrap ${ink}`}>
      <span className={`h-2 w-2 rounded-full ${dot} ${shows ? 'rl-live-dot' : ''}`} />
      <span className={state === 'connected' ? 'max-sm:sr-only' : ''}>{t(shows ? 'LiveConnected' : labelKey)}</span>
    </span>
  );
};

/** Hidden when the dashboard is configured with a single language. */
export const LanguagePicker: React.FC = () => {
  const { t, lang, setLang, supportedLanguages } = usePrefs();
  if (supportedLanguages.length < 2) return null;
  return (
    <SelectDropdown
      align="end"
      searchable={false}
      value={lang}
      options={supportedLanguages.map((l) => ({ value: l.code, label: l.nativeName, badge: l.code.toUpperCase() }))}
      onChange={setLang}
      icon={<Languages className="h-3.5 w-3.5" />}
      ariaLabel={t('PrefLanguage')}
      minMenuWidth={170}
      buttonClassName="[&>span:nth-child(2)]:hidden"
    />
  );
};

export const ThemeButton: React.FC = () => {
  const { t, theme, toggleTheme } = usePrefs();
  const label = t(theme === 'dark' ? 'SwitchToLight' : 'SwitchToDark');
  return (
    <button type="button" onClick={toggleTheme} title={label} aria-label={label} className="rl-btn w-8 px-0 text-ink-secondary">
      {theme === 'dark' ? <Sun className="h-3.5 w-3.5" /> : <Moon className="h-3.5 w-3.5" />}
    </button>
  );
};

export const TopBar: React.FC<{ activeView: NavViewId; isLive: boolean; onOpenMenu: () => void; currentUser: CurrentUserInfo | null }> = ({ activeView, isLive, onOpenMenu, currentUser }) => {
  const { t } = usePrefs();
  const config = getBootConfig();
  const [isLeaving, setIsLeaving] = useState(false);

  const signOut = async () => {
    setIsLeaving(true);
    try {
      await apiMutate('POST', '/api/auth/logout');
    } catch {
      // The page shows the sign-in form again when the session is gone.
    }
    window.location.reload();
  };

  return (
    <header className="sticky top-0 z-30 h-14 border-b border-borderc-subtle bg-surface-1">
      <div className="flex h-full w-full items-center justify-between gap-3 px-4 lg:px-6">
        <div className="flex min-w-0 items-center gap-3">
          <button type="button" onClick={onOpenMenu} className="rl-btn w-8 px-0 lg:hidden" aria-label={t('MainNavigation')}>
            <Menu className="h-4 w-4" />
          </button>
          <h1 className="truncate text-base font-semibold tracking-tight text-ink-primary">{t(NAV_ITEMS[activeView].labelKey)}</h1>
          <ConnectionBadge isLive={isLive} />
        </div>
        <div className="flex shrink-0 items-center gap-2">
          {!config.userManagementEnabled && config.basicAuthEnabled && (
            <span className="hidden items-center gap-1.5 text-2xs text-ink-muted sm:inline-flex">
              <Lock className="h-3 w-3" aria-hidden />
              {t('BasicAuthActive')}
            </span>
          )}
          <LanguagePicker />
          <ThemeButton />
          {config.userManagementEnabled && currentUser && (
            <button type="button" onClick={() => void signOut()} disabled={isLeaving} title={t('SignOut')} aria-label={t('SignOut')} className="rl-btn w-8 px-0 text-ink-secondary">
              <LogOut className="h-3.5 w-3.5 rtl:rotate-180" />
            </button>
          )}
        </div>
      </div>
    </header>
  );
};
