import { useSyncExternalStore } from 'react';

export type ConnectionState = 'connecting' | 'connected' | 'disconnected';

const HEARTBEAT_MS = 15_000;
const PROBE_TIMEOUT_MS = 8_000;
const MAX_RETRY_MS = 15_000;

/**
 * Single source of truth for whether the server answers. Every completed request counts as a sign of life; when none has been
 * seen for a while, or one failed, a small health request decides. One lost request therefore never shows as an outage, and
 * the state recovers on its own.
 */
class ConnectionMonitor {
  private state: ConnectionState = 'connecting';
  private pending = 0;
  private lastContact = 0;
  private failures = 0;
  private timer: ReturnType<typeof setTimeout> | undefined;
  private activeProbe: Promise<boolean> | null = null;
  private probeUrl = '';
  private readonly listeners = new Set<() => void>();
  private readonly reconnectListeners = new Set<() => void>();

  start(probeUrl: string): () => void {
    this.probeUrl = probeUrl;
    const wake = () => {
      if (document.visibilityState === 'hidden') return;
      if (this.state !== 'connected' || Date.now() - this.lastContact > HEARTBEAT_MS) void this.probe();
      else this.schedule();
    };
    const verify = () => void this.probe();

    document.addEventListener('visibilitychange', wake);
    window.addEventListener('pageshow', wake);
    window.addEventListener('focus', wake);
    // Being offline does not affect a server on the same machine, so both events only trigger a check.
    window.addEventListener('online', verify);
    window.addEventListener('offline', verify);
    void this.probe();

    return () => {
      clearTimeout(this.timer);
      document.removeEventListener('visibilitychange', wake);
      window.removeEventListener('pageshow', wake);
      window.removeEventListener('focus', wake);
      window.removeEventListener('online', verify);
      window.removeEventListener('offline', verify);
    };
  }

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  onReconnect(listener: () => void): () => void {
    this.reconnectListeners.add(listener);
    return () => this.reconnectListeners.delete(listener);
  }

  readonly getState = (): ConnectionState => this.state;
  readonly getPending = (): boolean => this.pending > 0;

  track(change: 1 | -1): void {
    const before = this.pending > 0;
    this.pending = Math.max(0, this.pending + change);
    if (before !== this.pending > 0) this.notify();
  }

  /** The server answered, whatever the answer was. */
  reportContact(): void {
    this.lastContact = Date.now();
    this.failures = 0;
    this.setState('connected');
    this.schedule();
  }

  /** A request did not reach the server. */
  reportFailure(): void {
    if (this.state !== 'disconnected') void this.probe();
  }

  probe(): Promise<boolean> {
    if (!this.probeUrl) return Promise.resolve(false);
    this.activeProbe ??= this.runProbe().finally(() => {
      this.activeProbe = null;
    });
    return this.activeProbe;
  }

  private async runProbe(): Promise<boolean> {
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), PROBE_TIMEOUT_MS);
    try {
      const response = await fetch(this.probeUrl, { credentials: 'same-origin', cache: 'no-store', signal: controller.signal });
      if (response.status >= 502 && response.status <= 504) throw new Error('unavailable');
      this.reportContact();
      return true;
    } catch {
      this.failures += 1;
      if (this.failures >= 2) this.setState('disconnected');
      this.schedule();
      return false;
    } finally {
      clearTimeout(timeout);
    }
  }

  private schedule(): void {
    clearTimeout(this.timer);
    const delay = this.failures === 0 ? HEARTBEAT_MS : Math.min(MAX_RETRY_MS, 500 * 2 ** this.failures);
    this.timer = setTimeout(() => {
      // A hidden tab stays silent and checks again when it becomes visible.
      if (document.visibilityState === 'hidden') return;
      if (this.failures === 0 && Date.now() - this.lastContact < HEARTBEAT_MS - 500) this.schedule();
      else void this.probe();
    }, delay);
  }

  private setState(next: ConnectionState): void {
    if (this.state === next) return;
    const recovered = this.state === 'disconnected' && next === 'connected';
    this.state = next;
    this.notify();
    if (recovered) this.reconnectListeners.forEach((listener) => listener());
  }

  private notify(): void {
    this.listeners.forEach((listener) => listener());
  }
}

export const connection = new ConnectionMonitor();

export const useConnectionState = (): ConnectionState => useSyncExternalStore(connection.subscribe, connection.getState);

/** Whether data is being loaded right now. */
export const useIsLoading = (): boolean => useSyncExternalStore(connection.subscribe, connection.getPending);
