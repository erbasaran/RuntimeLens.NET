import { useCallback, useEffect, useRef, useState } from 'react';
import type { GlobalFilterState, NavViewId } from '../types';
import { getDefaultTimeRange } from './timeRange';

export type ViewParams = Record<string, string>;

export interface Route {
  view: NavViewId;
  filters: GlobalFilterState;
  /** Filters that belong to the current view, such as the category of the trace list. */
  params: ViewParams;
}

const GLOBAL_KEYS = ['view', 'range', 'from', 'to', 'service', 'env', 'instance'];

function readRoute(isAllowed: (view: string) => view is NavViewId): Route {
  const query = new URLSearchParams(window.location.search);
  const get = (key: string) => query.get(key) ?? '';
  const view = get('view');
  const params: ViewParams = {};
  query.forEach((value, key) => {
    if (!GLOBAL_KEYS.includes(key) && value) params[key] = value;
  });
  return {
    view: isAllowed(view) ? view : 'overview',
    filters: {
      range: get('range') || (get('from') ? 'custom' : getDefaultTimeRange()),
      from: get('from'),
      to: get('to'),
      service: get('service'),
      env: get('env'),
      instance: get('instance'),
    },
    params,
  };
}

function toUrl({ view, filters, params }: Route): string {
  const query = new URLSearchParams();
  if (view !== 'overview') query.set('view', view);
  if (filters.range === 'custom') {
    if (filters.from) query.set('from', filters.from);
    if (filters.to) query.set('to', filters.to);
  } else {
    query.set('range', filters.range);
  }
  for (const key of ['service', 'env', 'instance'] as const) {
    if (filters[key]) query.set(key, filters[key]);
  }
  for (const [key, value] of Object.entries(params)) {
    if (value) query.set(key, value);
  }
  return `${window.location.pathname}?${query}`;
}

/** The address holds the whole selection, so every view can be bookmarked and shared, and the back button works. */
export function useRoute(isAllowed: (view: string) => view is NavViewId) {
  const [route, setRoute] = useState<Route>(() => readRoute(isAllowed));
  const current = useRef(route);

  const apply = useCallback((next: Route) => {
    current.current = next;
    setRoute(next);
  }, []);

  useEffect(() => {
    const onPopState = () => apply(readRoute(isAllowed));
    window.addEventListener('popstate', onPopState);
    return () => window.removeEventListener('popstate', onPopState);
  }, [apply, isAllowed]);

  const update = useCallback((change: (route: Route) => Route, push: boolean) => {
    const next = change(current.current);
    const url = toUrl(next);
    if (url !== `${window.location.pathname}${window.location.search}`) {
      window.history[push ? 'pushState' : 'replaceState'](null, '', url);
    }
    apply(next);
  }, [apply]);

  const navigate = useCallback((view: NavViewId, params: ViewParams = {}, filters?: Partial<GlobalFilterState>) => {
    update((previous) => ({ view, params, filters: { ...previous.filters, ...filters } }), true);
    window.scrollTo({ top: 0 });
  }, [update]);

  const setFilters = useCallback((filters: GlobalFilterState) => update((previous) => ({ ...previous, filters }), false), [update]);
  const setParams = useCallback(
    (change: ViewParams, push = false) => update((previous) => ({ ...previous, params: { ...previous.params, ...change } }), push),
    [update]
  );

  return { route, navigate, setFilters, setParams };
}
