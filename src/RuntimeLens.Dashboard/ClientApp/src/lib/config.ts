import type { DashboardUserRole, RuntimeLensBootConfig } from '../types';

declare global {
  interface Window {
    __RUNTIMELENS_I18N__?: Record<string, Record<string, string>>;
  }
}

const FALLBACK: RuntimeLensBootConfig = {
  routePrefix: '/runtimelens',
  defaultLanguage: 'en',
  defaultDir: 'ltr',
  defaultTheme: 'dark',
  defaultTimeRange: '15m',
  useUtcTimestamp: true,
  basicAuthEnabled: false,
  slowThresholdMs: 500,
  iconUrl: '/runtimelens/assets/icon.png',
  supportedLanguages: [{ code: 'en', nativeName: 'English', englishName: 'English', direction: 'ltr' }],
  i18n: { en: {} },
};

function readConfig(): RuntimeLensBootConfig {
  const i18n = window.__RUNTIMELENS_I18N__ ?? FALLBACK.i18n;
  try {
    const element = document.getElementById('runtimelens-config');
    if (element?.textContent) return { ...FALLBACK, ...(JSON.parse(element.textContent) as Partial<RuntimeLensBootConfig>), i18n };
  } catch {
    // A page without a readable configuration still works with the defaults.
  }
  return { ...FALLBACK, i18n };
}

let config: RuntimeLensBootConfig | null = null;

/** Settings the server rendered into the page. */
export function getBootConfig(): RuntimeLensBootConfig {
  config ??= readConfig();
  return config;
}

export function updateCurrentUser(user: RuntimeLensBootConfig['currentUser']): void {
  getBootConfig().currentUser = user;
}

/** Accounts that are limited to some services cannot use what concerns all of them, such as the audit log. */
export function isRestrictedToServices(): boolean {
  const { userManagementEnabled, currentUser } = getBootConfig();
  return Boolean(userManagementEnabled && currentUser && !currentUser.isRoot && currentUser.allServicesAccess === false);
}

const ROLE_LEVELS: Record<DashboardUserRole, number> = { Viewer: 0, Operator: 1, Admin: 2 };

export function hasRolePermission(required: DashboardUserRole): boolean {
  const { userManagementEnabled, currentUser } = getBootConfig();
  if (!userManagementEnabled || !currentUser || currentUser.isRoot) return true;
  return (ROLE_LEVELS[currentUser.role] ?? 0) >= ROLE_LEVELS[required];
}
