import { useCallback, useEffect, useRef, useState } from 'react';
import { apiGet, apiUrl, isAbortError, type QueryParams } from './api';

interface QueryState<T> {
  key: string;
  data: T | null;
  error: unknown;
}

export interface QueryResult<T> {
  data: T | null;
  /** Set when the newest attempt failed. Data of an earlier attempt stays available. */
  error: unknown;
  /** Nothing to show yet. */
  isLoading: boolean;
  /** The data belongs to other filters and is about to be replaced. */
  isStale: boolean;
  reload: () => void;
  mutate: (update: (data: T) => T) => void;
}

/**
 * Loads data and keeps it current. A refresh never interrupts a request that is still running for the same address, so slow
 * answers arrive even when the refresh interval is shorter than the response time.
 */
export function useQuery<T>(path: string | null, params?: QueryParams, refreshKey: unknown = 0): QueryResult<T> {
  const key = path === null ? '' : apiUrl(path, params);
  const [state, setState] = useState<QueryState<T>>({ key: '', data: null, error: null });
  const [attempt, setAttempt] = useState(0);
  const active = useRef<{ key: string; controller: AbortController } | null>(null);

  useEffect(() => {
    if (path === null) {
      active.current?.controller.abort();
      active.current = null;
      return;
    }
    if (active.current?.key === key) return;
    active.current?.controller.abort();

    const request = { key, controller: new AbortController() };
    active.current = request;
    apiGet<T>(path, params, request.controller.signal)
      .then((data) => {
        if (active.current === request) setState({ key, data, error: null });
      })
      .catch((error: unknown) => {
        if (active.current === request && !isAbortError(error)) setState((previous) => ({ ...previous, key, error }));
      })
      .finally(() => {
        if (active.current === request) active.current = null;
      });
  }, [key, refreshKey, attempt]);

  useEffect(
    () => () => {
      active.current?.controller.abort();
      active.current = null;
    },
    []
  );

  const reload = useCallback(() => setAttempt((n) => n + 1), []);
  const mutate = useCallback((update: (data: T) => T) => setState((s) => (s.data === null ? s : { ...s, data: update(s.data) })), []);

  return {
    data: state.data,
    error: state.error,
    isLoading: path !== null && state.data === null && state.error === null,
    isStale: state.data !== null && state.key !== key,
    reload,
    mutate,
  };
}

/** Follows a value with a delay, so that typing does not send a request per character. */
export function useDebounced<T>(value: T, delayMs = 250): T {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    const id = setTimeout(() => setDebounced(value), delayMs);
    return () => clearTimeout(id);
  }, [value, delayMs]);
  return debounced;
}
