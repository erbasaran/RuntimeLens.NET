import type { GlobalFilterState } from '../types';
import { getBootConfig } from './config';
import { parseInputTime } from './format';

export interface TimeBounds {
  fromUtc: string | null;
  toUtc: string | null;
}

const UNIT_MS: Record<string, number> = { m: 60_000, h: 3_600_000, d: 86_400_000 };
const NO_BOUNDS: TimeBounds = { fromUtc: null, toUtc: null };

export const getDefaultTimeRange = (): string => getBootConfig().defaultTimeRange?.trim().toLowerCase() || '15m';

function startOfDay(offsetDays: number): Date {
  const now = new Date();
  return getBootConfig().useUtcTimestamp
    ? new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate() + offsetDays))
    : new Date(now.getFullYear(), now.getMonth(), now.getDate() + offsetDays);
}

const bounds = (from: Date | null, to: Date | null): TimeBounds => ({ fromUtc: from?.toISOString() ?? null, toUtc: to?.toISOString() ?? null });

function resolveCalendarRange(range: string): TimeBounds | null {
  const weekday = getBootConfig().useUtcTimestamp ? new Date().getUTCDay() : new Date().getDay();
  switch (range) {
    case 'today':
      return bounds(startOfDay(0), null);
    case 'yesterday':
      return bounds(startOfDay(-1), new Date(startOfDay(0).getTime() - 1));
    case 'week':
    case 'this_week':
      return bounds(startOfDay(-((weekday + 6) % 7)), null);
    default:
      return null;
  }
}

/** Absolute limits of the selected range. An open end means "until now". */
export function resolveFilterBounds(filters: GlobalFilterState): TimeBounds {
  const range = (filters.range || '').trim().toLowerCase();
  if (range === 'custom') return bounds(parseInputTime(filters.from), parseInputTime(filters.to));
  const calendar = resolveCalendarRange(range);
  if (calendar) return calendar;
  const match = /^(\d+)([mhd])$/.exec(range);
  return match ? bounds(new Date(Date.now() - Number(match[1]) * UNIT_MS[match[2]]), null) : NO_BOUNDS;
}

/** Query parameters all telemetry requests share. Relative ranges stay relative so that the server can cache their results. */
export function globalFilterParams(filters: GlobalFilterState): Record<string, string> {
  const params: Record<string, string> = {};
  const range = (filters.range || '').trim().toLowerCase();
  if (range === 'custom' || resolveCalendarRange(range)) {
    const { fromUtc, toUtc } = resolveFilterBounds(filters);
    if (fromUtc) params.from = fromUtc;
    if (toUtc) params.to = toUtc;
  } else if (range) {
    params.range = range;
  }
  if (filters.service) params.service = filters.service;
  if (filters.env) params.env = filters.env;
  if (filters.instance) params.instance = filters.instance;
  return params;
}

/** A range that ended in the past does not change anymore. */
export function isLiveRange(filters: GlobalFilterState): boolean {
  const { toUtc } = resolveFilterBounds(filters);
  return !toUtc || new Date(toUtc).getTime() > Date.now() - 15_000;
}
