import React, { createContext, useCallback, useContext, useEffect, useMemo, useState } from 'react';
import type { LanguageInfo } from '../types';
import { getBootConfig } from './config';
import { setFormatLanguage } from './format';

export type Theme = 'dark' | 'light';
/** Fills in `{name}` and picks the singular or plural in `{name|error|errors}` by the value of `name`. */
function interpolate(text: string, language: string, values: Record<string, string | number>): string {
  return text.replace(/\{(\w+)(?:\|([^|}]*)\|([^}]*))?\}/g, (match, name: string, singular?: string, plural?: string) => {
    if (!(name in values)) return match;
    const value = String(values[name]);
    if (singular === undefined || plural === undefined) return value;
    return value === '1' || (language === 'fr' && value === '0') ? singular : plural;
  });
}

export type Translate = (key: string, options?: string | Record<string, string | number>) => string;

interface Preferences {
  lang: string;
  theme: Theme;
  autoRefreshMs: number;
  sidebarCollapsed: boolean;
}

interface AppPreferencesContextValue extends Preferences {
  dir: 'ltr' | 'rtl';
  isUserPrefsPersisted: boolean;
  supportedLanguages: LanguageInfo[];
  setLang: (code: string) => void;
  toggleTheme: () => void;
  setTheme: (theme: Theme) => void;
  setAutoRefreshMs: (ms: number) => void;
  toggleSidebar: () => void;
  t: Translate;
}

const AppPreferencesContext = createContext<AppPreferencesContextValue | null>(null);

// The theme has its own entry because the page applies it before this script runs.
const THEME_KEY = 'runtimelens.theme';
const SHARED_KEY = 'runtimelens.prefs';
const LEGACY_LANGUAGE_KEY = 'runtimelens.lang';
const LEGACY_SIDEBAR_KEY = 'runtimelens.sidebar.collapsed';
const MAX_REFRESH_MS = 24 * 3_600_000;

function readStorage(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

function writeStorage(key: string, value: string): void {
  try {
    localStorage.setItem(key, value);
  } catch {
    // Private windows may refuse to store anything.
  }
}

function readPreferences(key: string): Partial<Preferences> {
  try {
    const value: unknown = JSON.parse(readStorage(key) ?? '{}');
    return value && typeof value === 'object' ? (value as Partial<Preferences>) : {};
  } catch {
    return {};
  }
}

const isTheme = (value: unknown): value is Theme => value === 'dark' || value === 'light';
const isRefreshInterval = (value: unknown): value is number => typeof value === 'number' && (value === 0 || (value >= 1000 && value <= MAX_REFRESH_MS));

function loadPreferences(storageKey: string): Preferences {
  const { i18n, defaultLanguage, defaultTheme } = getBootConfig(); // i18n only contains the languages that are offered
  // A signed-in account keeps its own settings; without them, the last ones used in this browser apply.
  const candidates = [readPreferences(storageKey), readPreferences(SHARED_KEY), { lang: readStorage(LEGACY_LANGUAGE_KEY) ?? undefined, sidebarCollapsed: readStorage(LEGACY_SIDEBAR_KEY) === 'true' }];
  const pick = <K extends keyof Preferences>(key: K, isValid: (value: unknown) => boolean, fallback: Preferences[K]): Preferences[K] =>
    (candidates.find((c) => isValid(c[key]))?.[key] as Preferences[K] | undefined) ?? fallback;
  const storedTheme = readStorage(THEME_KEY);

  return {
    lang: pick('lang', (value) => typeof value === 'string' && value in i18n, defaultLanguage),
    theme: pick('theme', isTheme, isTheme(storedTheme) ? storedTheme : defaultTheme === 'light' ? 'light' : 'dark'),
    autoRefreshMs: pick('autoRefreshMs', isRefreshInterval, 0),
    sidebarCollapsed: pick('sidebarCollapsed', (value) => typeof value === 'boolean', false),
  };
}

export const AppPreferencesProvider: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  const config = getBootConfig();
  const accountId = config.userManagementEnabled && !config.loginMode && !config.publicMode ? config.currentUser?.id : undefined;
  const storageKey = accountId ? `${SHARED_KEY}.${accountId}` : SHARED_KEY;

  const [preferences, setPreferences] = useState<Preferences>(() => loadPreferences(storageKey));
  const { lang, theme } = preferences;
  const dir = config.supportedLanguages.find((l) => l.code === lang)?.direction === 'rtl' ? 'rtl' : 'ltr';

  // Views format numbers while they render, so the language must be set before.
  setFormatLanguage(lang);

  useEffect(() => {
    const root = document.documentElement;
    root.lang = lang;
    root.dir = dir;
    root.setAttribute('data-theme', theme);
    writeStorage(THEME_KEY, theme);
    writeStorage(SHARED_KEY, JSON.stringify(preferences));
    if (storageKey !== SHARED_KEY) writeStorage(storageKey, JSON.stringify(preferences));
  }, [preferences, storageKey, lang, dir, theme]);

  const change = useCallback((patch: Partial<Preferences>) => setPreferences((current) => ({ ...current, ...patch })), []);

  const t = useCallback<Translate>(
    (key, options) => {
      const value = config.i18n[lang]?.[key] ?? config.i18n.en?.[key] ?? (typeof options === 'string' ? options : key);
      return typeof options === 'object' ? interpolate(value, lang, options) : value;
    },
    [config, lang]
  );

  const value = useMemo<AppPreferencesContextValue>(
    () => ({
      ...preferences,
      dir,
      isUserPrefsPersisted: Boolean(accountId),
      supportedLanguages: config.supportedLanguages,
      setLang: (code) => {
        if (code in config.i18n) change({ lang: code });
      },
      toggleTheme: () => setPreferences((current) => ({ ...current, theme: current.theme === 'dark' ? 'light' : 'dark' })),
      setTheme: (next) => change({ theme: next }),
      setAutoRefreshMs: (ms) => change({ autoRefreshMs: isRefreshInterval(ms) ? ms : 0 }),
      toggleSidebar: () => setPreferences((current) => ({ ...current, sidebarCollapsed: !current.sidebarCollapsed })),
      t,
    }),
    [preferences, dir, accountId, config, change, t]
  );

  return <AppPreferencesContext.Provider value={value}>{children}</AppPreferencesContext.Provider>;
};

export function usePrefs(): AppPreferencesContextValue {
  const context = useContext(AppPreferencesContext);
  if (!context) throw new Error('usePrefs must be used within AppPreferencesProvider');
  return context;
}
