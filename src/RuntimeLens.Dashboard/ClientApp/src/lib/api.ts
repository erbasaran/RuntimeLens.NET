import type { DashboardUserRole, GlobalFilterState, RuntimeLensBootConfig } from '../types';

export function hasRolePermission(required: DashboardUserRole): boolean {
  const cfg = getBootConfig();
  if (!cfg.userManagementEnabled || !cfg.currentUser) return true;
  if (cfg.currentUser.isRoot || cfg.currentUser.role === 'Admin') return true;
  if (required === 'Operator') return cfg.currentUser.role === 'Operator';
  if (required === 'Viewer') return cfg.currentUser.role === 'Viewer' || cfg.currentUser.role === 'Operator';
  return false;
}

export function getBootConfig(): RuntimeLensBootConfig {
  const cfg = window.__RUNTIMELENS_CONFIG__;
  if (cfg) return cfg;
  return {
    routePrefix: '/runtimelens',
    defaultLanguage: 'en',
    defaultDir: 'ltr',
    defaultTheme: 'dark',
    defaultTimeRange: '15m',
    useUtcTimestamp: true,
    basicAuthEnabled: false,
    slowThresholdMs: 500,
    iconUrl: '/runtimelens/assets/icon.png',
    supportedLanguages: [
      { code: 'en', nativeName: 'English', englishName: 'English', direction: 'ltr' },
      { code: 'tr', nativeName: 'Türkçe', englishName: 'Turkish', direction: 'ltr' },
      { code: 'de', nativeName: 'Deutsch', englishName: 'German', direction: 'ltr' },
      { code: 'fr', nativeName: 'Français', englishName: 'French', direction: 'ltr' },
      { code: 'ar', nativeName: 'العربية', englishName: 'Arabic', direction: 'rtl' },
    ],
    i18n: { en: {} },
  };
}

export function apiUrl(path: string, params?: Record<string, string | number | boolean | undefined | null>): string {
  const prefix = getBootConfig().routePrefix.replace(/\/$/, '');
  const full = `${prefix}${path.startsWith('/') ? path : `/${path}`}`;
  if (!params) return full;
  const sp = new URLSearchParams();
  for (const [k, v] of Object.entries(params)) {
    if (v !== undefined && v !== null && v !== '') {
      sp.set(k, String(v));
    }
  }
  const qs = sp.toString();
  return qs ? `${full}?${qs}` : full;
}

export function getDefaultTimeRange(): string {
  const r = getBootConfig().defaultTimeRange?.trim().toLowerCase();
  return r || '15m';
}

export function resolveFilterBounds(filters: GlobalFilterState): { fromUtc: string | null; toUtc: string | null } {
  if (filters.range === 'custom') {
    const f = filters.from ? new Date(filters.from) : null;
    const t = filters.to ? new Date(filters.to) : null;
    const fIso = f && !Number.isNaN(f.getTime()) ? f.toISOString() : null;
    const tIso = t && !Number.isNaN(t.getTime()) ? t.toISOString() : null;
    return { fromUtc: fIso, toUtc: tIso };
  }

  const r = (filters.range || '').trim().toLowerCase();
  if (!r || r === 'all') return { fromUtc: null, toUtc: null };

  const now = new Date();
  if (r === 'today') {
    const start = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate(), 0, 0, 0, 0));
    return { fromUtc: start.toISOString(), toUtc: now.toISOString() };
  }
  if (r === 'yesterday') {
    const start = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate() - 1, 0, 0, 0, 0));
    const end = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate(), 0, 0, 0, -1));
    return { fromUtc: start.toISOString(), toUtc: end.toISOString() };
  }
  if (r === 'week' || r === 'this_week') {
    const day = now.getUTCDay();
    const diff = (day + 6) % 7;
    const start = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate() - diff, 0, 0, 0, 0));
    return { fromUtc: start.toISOString(), toUtc: now.toISOString() };
  }

  const match = /^(\d+)([mhd])$/.exec(r);
  if (match) {
    const n = Number(match[1]);
    const unit = match[2];
    const mult = unit === 'm' ? 60_000 : unit === 'h' ? 3_600_000 : 86_400_000;
    return {
      fromUtc: new Date(now.getTime() - n * mult).toISOString(),
      toUtc: now.toISOString(),
    };
  }

  return { fromUtc: null, toUtc: null };
}

export function toDatetimeLocalValue(date: Date): string {
  const pad = (v: number) => String(v).padStart(2, '0');
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

export function globalFilterParams(filters: GlobalFilterState): Record<string, string> {
  const out: Record<string, string> = {};
  if (filters.range === 'custom') {
    const bounds = resolveFilterBounds(filters);
    if (bounds.fromUtc) out.from = bounds.fromUtc;
    if (bounds.toUtc) out.to = bounds.toUtc;
  } else if (filters.range && filters.range !== 'all') {
    out.range = filters.range;
  }
  if (filters.service) out.service = filters.service;
  if (filters.env) out.env = filters.env;
  if (filters.instance) out.instance = filters.instance;
  return out;
}

export type ConnectionState = 'connecting' | 'connected' | 'disconnected';

type ConnectionListener = (state: ConnectionState) => void;

let currentConnectionState: ConnectionState = 'connecting';
const connectionListeners = new Set<ConnectionListener>();

export function getConnectionState(): ConnectionState {
  return currentConnectionState;
}

export function reportConnectionState(next: ConnectionState): void {
  if (currentConnectionState === next) return;
  currentConnectionState = next;
  connectionListeners.forEach((fn) => {
    try {
      fn(next);
    } catch {
      // ignore subscriber errors
    }
  });
}

export function subscribeConnectionState(listener: ConnectionListener): () => void {
  connectionListeners.add(listener);
  return () => {
    connectionListeners.delete(listener);
  };
}

export class ApiError extends Error {
  status?: number;
  isNetworkError: boolean;

  constructor(message: string, opts?: { status?: number; isNetworkError?: boolean }) {
    super(message);
    this.name = 'ApiError';
    this.status = opts?.status;
    this.isNetworkError = Boolean(opts?.isNetworkError);
  }
}

export function isAbortError(err: unknown): boolean {
  return err instanceof DOMException
    ? err.name === 'AbortError'
    : Boolean(err && typeof err === 'object' && 'name' in err && (err as { name?: string }).name === 'AbortError');
}

export function formatApiError(err: unknown, fallback = 'Request failed'): string {
  if (err instanceof ApiError) return err.message;
  if (err instanceof Error && err.message) return err.message;
  return fallback;
}

async function handleResponse<T>(resp: Response, requestPath?: string): Promise<T> {
  if (resp.status >= 502 && resp.status <= 504) {
    reportConnectionState('disconnected');
  } else {
    reportConnectionState('connected');
  }

  if (!resp.ok) {
    if (
      resp.status === 401 &&
      getBootConfig().userManagementEnabled &&
      !getBootConfig().loginMode &&
      !(requestPath && requestPath.startsWith('/api/auth/'))
    ) {
      window.location.reload();
    }
    let msg = `HTTP ${resp.status}`;
    try {
      const txt = await resp.text();
      if (txt) {
        try {
          const j = JSON.parse(txt);
          if (j?.error) msg = j.error;
        } catch {
          msg = txt.slice(0, 180);
        }
      }
    } catch {
      // ignore
    }
    throw new ApiError(msg, { status: resp.status, isNetworkError: resp.status >= 502 && resp.status <= 504 });
  }
  return (await resp.json()) as T;
}

export async function apiGet<T>(
  path: string,
  params?: Record<string, string | number | boolean | undefined | null>,
  signal?: AbortSignal
): Promise<T> {
  let resp: Response;
  try {
    resp = await fetch(apiUrl(path, params), {
      method: 'GET',
      credentials: 'same-origin',
      headers: { Accept: 'application/json' },
      cache: 'no-store',
      signal,
    });
  } catch (err) {
    if (isAbortError(err)) throw err;
    reportConnectionState('disconnected');
    throw new ApiError('Network connection failed', { isNetworkError: true });
  }
  return handleResponse<T>(resp, path);
}

export async function apiMutate<T>(
  method: 'POST' | 'PUT' | 'DELETE',
  path: string,
  body?: unknown
): Promise<T> {
  let resp: Response;
  try {
    resp = await fetch(apiUrl(path), {
      method,
      credentials: 'same-origin',
      headers: {
        Accept: 'application/json',
        'Content-Type': 'application/json',
        'X-RuntimeLens-CSRF': '1',
      },
      body: body !== undefined ? JSON.stringify(body) : undefined,
    });
  } catch (err) {
    if (isAbortError(err)) throw err;
    reportConnectionState('disconnected');
    throw new ApiError('Network connection failed', { isNetworkError: true });
  }
  return handleResponse<T>(resp, path);
}

export async function checkBackendHealth(signal?: AbortSignal): Promise<boolean> {
  try {
    const resp = await fetch(apiUrl('/api/health'), {
      method: 'GET',
      credentials: 'same-origin',
      headers: { Accept: 'application/json' },
      cache: 'no-store',
      signal,
    });
    if (resp.status >= 502 && resp.status <= 504) {
      reportConnectionState('disconnected');
      return false;
    }
    if (resp.status === 401 && getBootConfig().userManagementEnabled && !getBootConfig().loginMode) {
      reportConnectionState('connected');
      window.location.reload();
      return false;
    }
    reportConnectionState('connected');
    return resp.ok;
  } catch (err) {
    if (isAbortError(err)) return currentConnectionState === 'connected';
    reportConnectionState('disconnected');
    return false;
  }
}

export function formatDuration(ms: number | null | undefined): string {
  const val = Number(ms ?? 0);
  if (!Number.isFinite(val)) return '0 ms';
  if (val < 1) return `${val.toFixed(2)} ms`;
  if (val < 1000) return `${val.toFixed(1)} ms`;
  return `${(val / 1000).toFixed(2)} s`;
}

export function formatBytes(bytes: number | null | undefined): string {
  const val = Number(bytes ?? 0);
  if (!Number.isFinite(val) || val === 0) return '0 B';
  const sign = val < 0 ? '-' : '';
  const abs = Math.abs(val);
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  const idx = Math.min(units.length - 1, Math.floor(Math.log(abs) / Math.log(1024)));
  const scaled = abs / Math.pow(1024, idx);
  return `${sign}${scaled >= 100 ? scaled.toFixed(0) : scaled >= 10 ? scaled.toFixed(1) : scaled.toFixed(2)} ${units[idx]}`;
}

export function formatCompact(n: number | null | undefined): string {
  const val = Number(n ?? 0);
  if (!Number.isFinite(val)) return '0';
  if (Math.abs(val) >= 1_000_000) return `${(val / 1_000_000).toFixed(1)}M`;
  if (Math.abs(val) >= 1_000) return `${(val / 1_000).toFixed(1)}K`;
  return Number.isInteger(val) ? String(val) : val.toFixed(1);
}

export function formatTimestamp(iso: string | null | undefined, useUtc = getBootConfig().useUtcTimestamp): string {
  if (!iso) return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return String(iso);
  if (useUtc) {
    const y = d.getUTCFullYear();
    const m = String(d.getUTCMonth() + 1).padStart(2, '0');
    const day = String(d.getUTCDate()).padStart(2, '0');
    const h = String(d.getUTCHours()).padStart(2, '0');
    const min = String(d.getUTCMinutes()).padStart(2, '0');
    const s = String(d.getUTCSeconds()).padStart(2, '0');
    const ms = String(d.getUTCMilliseconds()).padStart(3, '0');
    return `${y}-${m}-${day} ${h}:${min}:${s}.${ms}`;
  }
  return d.toLocaleString();
}

export function formatShortTime(iso: string | null | undefined, useUtc = getBootConfig().useUtcTimestamp): string {
  if (!iso) return '';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  if (useUtc) {
    return `${String(d.getUTCHours()).padStart(2, '0')}:${String(d.getUTCMinutes()).padStart(2, '0')}:${String(d.getUTCSeconds()).padStart(2, '0')}`;
  }
  return d.toLocaleTimeString([], { hour12: false });
}

export function formatUptime(seconds: number | null | undefined): string {
  const s = Math.max(0, Math.floor(Number(seconds ?? 0)));
  const d = Math.floor(s / 86400);
  const h = Math.floor((s % 86400) / 3600);
  const m = Math.floor((s % 3600) / 60);
  const rem = s % 60;
  if (d > 0) return `${d}d ${h}h ${m}m`;
  if (h > 0) return `${h}h ${m}m ${rem}s`;
  if (m > 0) return `${m}m ${rem}s`;
  return `${rem}s`;
}

export async function copyToClipboard(text: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    try {
      const ta = document.createElement('textarea');
      ta.value = text;
      ta.style.position = 'fixed';
      ta.style.opacity = '0';
      document.body.appendChild(ta);
      ta.select();
      document.execCommand('copy');
      document.body.removeChild(ta);
      return true;
    } catch {
      return false;
    }
  }
}
