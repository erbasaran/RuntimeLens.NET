import React, { createContext, useCallback, useContext, useEffect, useMemo, useState } from 'react';
import type { LanguageInfo } from '../types';
import { getBootConfig } from './api';

interface PersistedUserPrefs {
  lang?: string;
  theme?: 'dark' | 'light';
  autoRefreshMs?: number;
  sidebarCollapsed?: boolean;
}

interface AppPreferencesContextValue {
  lang: string;
  dir: 'ltr' | 'rtl';
  theme: 'dark' | 'light';
  autoRefreshMs: number;
  sidebarCollapsed: boolean;
  isUserPrefsPersisted: boolean;
  supportedLanguages: LanguageInfo[];
  setLang: (code: string) => void;
  setTheme: (t: 'dark' | 'light') => void;
  toggleTheme: () => void;
  setAutoRefreshMs: (ms: number) => void;
  setSidebarCollapsed: (collapsed: boolean) => void;
  toggleSidebar: () => void;
  t: (key: string, fallback?: string) => string;
}

const AppPreferencesContext = createContext<AppPreferencesContextValue | null>(null);

const LANG_STORAGE_KEY = 'runtimelens.lang';
const THEME_STORAGE_KEY = 'runtimelens.theme';
const SIDEBAR_STORAGE_KEY = 'runtimelens.sidebar.collapsed';
const USER_PREFS_PREFIX = 'runtimelens.prefs.';

function readUserPrefs(storageKey: string | null): PersistedUserPrefs | null {
  if (!storageKey) return null;
  try {
    const raw = localStorage.getItem(storageKey);
    if (!raw) return null;
    const parsed = JSON.parse(raw);
    return parsed && typeof parsed === 'object' ? (parsed as PersistedUserPrefs) : null;
  } catch {
    return null;
  }
}

function sanitizeAutoRefreshMs(value: unknown): number | null {
  if (typeof value !== 'number' || !Number.isFinite(value)) return null;
  if (value === 0) return 0;
  if (value >= 1_000 && value <= 24 * 3_600_000) return Math.round(value);
  return null;
}

export const AppPreferencesProvider: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  const cfg = useMemo(() => getBootConfig(), []);

  const userPrefsKey = useMemo(() => {
    if (cfg.userManagementEnabled && cfg.currentUser?.id && !cfg.loginMode && !cfg.publicMode) {
      return `${USER_PREFS_PREFIX}${cfg.currentUser.id}`;
    }
    return null;
  }, [cfg.userManagementEnabled, cfg.currentUser?.id, cfg.loginMode, cfg.publicMode]);

  const initialUserPrefs = useMemo(() => readUserPrefs(userPrefsKey), [userPrefsKey]);

  const [lang, setLangState] = useState<string>(() => {
    if (initialUserPrefs?.lang && cfg.i18n[initialUserPrefs.lang]) {
      return initialUserPrefs.lang;
    }
    try {
      const saved = localStorage.getItem(LANG_STORAGE_KEY);
      if (saved && cfg.i18n[saved]) return saved;
    } catch {
      // ignore storage errors
    }
    return cfg.defaultLanguage || 'en';
  });

  const [theme, setThemeState] = useState<'dark' | 'light'>(() => {
    if (initialUserPrefs?.theme === 'dark' || initialUserPrefs?.theme === 'light') {
      return initialUserPrefs.theme;
    }
    try {
      const saved = localStorage.getItem(THEME_STORAGE_KEY);
      if (saved === 'dark' || saved === 'light') return saved;
    } catch {
      // ignore
    }
    return cfg.defaultTheme === 'light' ? 'light' : 'dark';
  });

  const [autoRefreshMs, setAutoRefreshMsState] = useState<number>(() => {
    if (userPrefsKey) {
      const restored = sanitizeAutoRefreshMs(initialUserPrefs?.autoRefreshMs);
      if (restored !== null) return restored;
    }
    return 0;
  });

  const [sidebarCollapsed, setSidebarCollapsedState] = useState<boolean>(() => {
    if (typeof initialUserPrefs?.sidebarCollapsed === 'boolean') {
      return initialUserPrefs.sidebarCollapsed;
    }
    try {
      return localStorage.getItem(SIDEBAR_STORAGE_KEY) === 'true';
    } catch {
      return false;
    }
  });

  const dir: 'ltr' | 'rtl' = useMemo(() => {
    const info = cfg.supportedLanguages.find((l) => l.code.toLowerCase() === lang.toLowerCase());
    return info?.direction === 'rtl' || lang.toLowerCase() === 'ar' ? 'rtl' : 'ltr';
  }, [cfg.supportedLanguages, lang]);

  // Apply DOM attributes + persist globally (for login/anonymous)
  useEffect(() => {
    document.documentElement.lang = lang;
    document.documentElement.dir = dir;
    try {
      localStorage.setItem(LANG_STORAGE_KEY, lang);
    } catch {
      // ignore
    }
  }, [lang, dir]);

  useEffect(() => {
    document.documentElement.setAttribute('data-theme', theme);
    try {
      localStorage.setItem(THEME_STORAGE_KEY, theme);
    } catch {
      // ignore
    }
  }, [theme]);

  useEffect(() => {
    try {
      localStorage.setItem(SIDEBAR_STORAGE_KEY, String(sidebarCollapsed));
    } catch {
      // ignore
    }
  }, [sidebarCollapsed]);

  // Persist complete per-user preference profile when persistent storage + authenticated session is active
  useEffect(() => {
    if (!userPrefsKey) return;
    try {
      const payload: PersistedUserPrefs = {
        lang,
        theme,
        autoRefreshMs,
        sidebarCollapsed,
      };
      localStorage.setItem(userPrefsKey, JSON.stringify(payload));
    } catch {
      // ignore quota/private-mode errors
    }
  }, [userPrefsKey, lang, theme, autoRefreshMs, sidebarCollapsed]);

  const setLang = useCallback(
    (code: string) => {
      const normalized = code.toLowerCase();
      if (cfg.i18n[normalized]) {
        setLangState(normalized);
      }
    },
    [cfg.i18n]
  );

  const setTheme = useCallback((next: 'dark' | 'light') => {
    setThemeState(next);
  }, []);

  const toggleTheme = useCallback(() => {
    setThemeState((prev) => (prev === 'dark' ? 'light' : 'dark'));
  }, []);

  const setAutoRefreshMs = useCallback((ms: number) => {
    const clean = sanitizeAutoRefreshMs(ms);
    setAutoRefreshMsState(clean ?? 0);
  }, []);

  const setSidebarCollapsed = useCallback((collapsed: boolean) => {
    setSidebarCollapsedState(Boolean(collapsed));
  }, []);

  const toggleSidebar = useCallback(() => {
    setSidebarCollapsedState((prev) => !prev);
  }, []);

  const t = useCallback(
    (key: string, fallback?: string): string => {
      const activeDict = cfg.i18n[lang];
      if (activeDict && activeDict[key]) return activeDict[key];
      const enDict = cfg.i18n.en;
      if (enDict && enDict[key]) return enDict[key];
      return fallback ?? key;
    },
    [cfg.i18n, lang]
  );

  const value = useMemo<AppPreferencesContextValue>(
    () => ({
      lang,
      dir,
      theme,
      autoRefreshMs,
      sidebarCollapsed,
      isUserPrefsPersisted: Boolean(userPrefsKey),
      supportedLanguages: cfg.supportedLanguages,
      setLang,
      setTheme,
      toggleTheme,
      setAutoRefreshMs,
      setSidebarCollapsed,
      toggleSidebar,
      t,
    }),
    [
      lang,
      dir,
      theme,
      autoRefreshMs,
      sidebarCollapsed,
      userPrefsKey,
      cfg.supportedLanguages,
      setLang,
      setTheme,
      toggleTheme,
      setAutoRefreshMs,
      setSidebarCollapsed,
      toggleSidebar,
      t,
    ]
  );

  return <AppPreferencesContext.Provider value={value}>{children}</AppPreferencesContext.Provider>;
};

export function usePrefs(): AppPreferencesContextValue {
  const ctx = useContext(AppPreferencesContext);
  if (!ctx) throw new Error('usePrefs must be used within AppPreferencesProvider');
  return ctx;
}
