import { getBootConfig } from './config';
import { connection } from './connection';

export { getBootConfig, hasRolePermission } from './config';
export { formatBytes, formatCompact, formatDuration, formatShortTime, formatTimestamp, formatUptime } from './format';
export { getDefaultTimeRange, globalFilterParams, resolveFilterBounds } from './timeRange';

export type QueryParams = Record<string, string | number | boolean | undefined | null>;
export type ApiErrorKind = 'network' | 'timeout' | 'storage' | 'forbidden' | 'notFound' | 'server' | 'request';

const REQUEST_TIMEOUT_MS = 30_000;

export class ApiError extends Error {
  constructor(
    message: string,
    readonly kind: ApiErrorKind,
    readonly status?: number,
    /** Identifies errors the user interface explains itself. */
    readonly code?: string
  ) {
    super(message);
    this.name = 'ApiError';
  }
}

export function apiUrl(path: string, params?: QueryParams): string {
  const url = `${getBootConfig().routePrefix.replace(/\/$/, '')}${path}`;
  const query = new URLSearchParams();
  for (const [key, value] of Object.entries(params ?? {})) {
    if (value !== undefined && value !== null && value !== '') query.set(key, String(value));
  }
  const search = query.toString();
  return search ? `${url}?${search}` : url;
}

export const isAbortError = (error: unknown): boolean => (error as { name?: string } | null)?.name === 'AbortError';

export const formatApiError = (error: unknown, fallback = 'Request failed'): string => (error instanceof Error && error.message ? error.message : fallback);

function getKind(status: number, code: string | undefined): ApiErrorKind {
  if (code === 'STORAGE_UNAVAILABLE') return 'storage';
  if (status === 502 || status === 503 || status === 504) return 'network';
  if (status === 403) return 'forbidden';
  if (status === 404) return 'notFound';
  return status >= 500 ? 'server' : 'request';
}

async function createError(response: Response): Promise<ApiError> {
  let message = `HTTP ${response.status}`;
  let code: string | undefined;
  try {
    const body = await response.text();
    try {
      const json = JSON.parse(body) as { error?: unknown; code?: string };
      if (json.error) message = String(json.error);
      code = json.code;
    } catch {
      if (body && !body.trimStart().startsWith('<')) message = body.slice(0, 180);
    }
  } catch {
    // The status alone describes the error.
  }
  return new ApiError(message, getKind(response.status, code), response.status, code);
}

function handleExpiredSession(path: string): void {
  const { userManagementEnabled, loginMode, publicMode } = getBootConfig();
  // The page then shows the sign-in form.
  if (userManagementEnabled && !loginMode && !publicMode && !path.startsWith('/api/auth/')) window.location.reload();
}

async function send<T>(path: string, url: string, init: RequestInit, signal?: AbortSignal): Promise<T> {
  const controller = new AbortController();
  const abort = () => controller.abort();
  let timedOut = false;
  const timeout = setTimeout(() => {
    timedOut = true;
    controller.abort();
  }, REQUEST_TIMEOUT_MS);
  if (signal?.aborted) controller.abort();
  signal?.addEventListener('abort', abort);

  try {
    const response = await fetch(url, { ...init, credentials: 'same-origin', cache: 'no-store', signal: controller.signal });
    if (!response.ok) {
      const error = await createError(response);
      if (error.kind === 'network') connection.reportFailure();
      else connection.reportContact();
      if (response.status === 401) handleExpiredSession(path);
      throw error;
    }
    const result = (await response.json()) as T;
    connection.reportContact();
    return result;
  } catch (error) {
    if (error instanceof ApiError || (isAbortError(error) && !timedOut)) throw error;
    connection.reportFailure();
    throw timedOut ? new ApiError('The server did not answer in time.', 'timeout') : new ApiError('The server could not be reached.', 'network');
  } finally {
    clearTimeout(timeout);
    signal?.removeEventListener('abort', abort);
  }
}

export async function apiGet<T>(path: string, params?: QueryParams, signal?: AbortSignal): Promise<T> {
  connection.track(1);
  try {
    return await send<T>(path, apiUrl(path, params), { method: 'GET', headers: { Accept: 'application/json' } }, signal);
  } finally {
    connection.track(-1);
  }
}

export function apiMutate<T>(method: 'POST' | 'PUT' | 'DELETE', path: string, body?: unknown, signal?: AbortSignal): Promise<T> {
  return send<T>(
    path,
    apiUrl(path),
    {
      method,
      headers: { Accept: 'application/json', 'Content-Type': 'application/json', 'X-RuntimeLens-CSRF': '1' },
      body: body === undefined ? undefined : JSON.stringify(body),
    },
    signal
  );
}

export async function copyToClipboard(value: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(value);
    return true;
  } catch {
    // The clipboard API needs a secure context; dashboards in internal networks often run without TLS.
    const area = document.createElement('textarea');
    area.value = value;
    area.style.position = 'fixed';
    area.style.opacity = '0';
    document.body.appendChild(area);
    area.select();
    try {
      return document.execCommand('copy');
    } finally {
      area.remove();
    }
  }
}
