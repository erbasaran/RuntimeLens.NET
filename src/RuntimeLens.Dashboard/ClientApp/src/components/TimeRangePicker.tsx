import React, { useRef, useState } from 'react';
import { ArrowRight, Calendar, ChevronDown, ChevronLeft, ChevronRight, Clock, History } from 'lucide-react';
import type { GlobalFilterState } from '../types';
import { formatTimestamp, formatUptime, getTimeZoneLabel, parseInputTime, toInputTime } from '../lib/format';
import { type Translate, usePrefs } from '../lib/i18n';
import { isLiveRange, resolveFilterBounds } from '../lib/timeRange';
import { Popover } from './Popover';
import { SelectDropdown } from './SelectDropdown';

type RangeValue = Pick<GlobalFilterState, 'range' | 'from' | 'to'>;

const RECENT_KEY = 'runtimelens.recentRanges';
const MAX_RECENT = 3;
const MAX_AMOUNT: Record<string, number> = { m: 10_080, h: 720, d: 365 };

const PRESETS = ['5m', '15m', '30m', '1h', '3h', '6h', '12h', '24h', '7d', '30d', 'today', 'yesterday', 'week', 'all'];
const PRESET_KEYS: Record<string, string> = { today: 'RangeToday', yesterday: 'RangeYesterday', week: 'RangeThisWeek', all: 'RangeAll' };
const UNIT_KEYS: Record<string, string> = { m: 'TimeUnitMinutes', h: 'TimeUnitHours', d: 'TimeUnitDays' };

function readRecent(): RangeValue[] {
  try {
    const value: unknown = JSON.parse(localStorage.getItem(RECENT_KEY) ?? '[]');
    return Array.isArray(value) ? value.filter((v): v is RangeValue => typeof v?.range === 'string').slice(0, MAX_RECENT) : [];
  } catch {
    return [];
  }
}

export function formatRangeLabel({ range, from, to }: RangeValue, t: Translate): string {
  if (range === 'custom') {
    const limits = [from, to].map((value) => formatTimestamp(parseInputTime(value), false));
    // The day is only repeated when the range spans several.
    return `${limits[0]} – ${limits[0].slice(0, 10) === limits[1].slice(0, 10) ? limits[1].slice(11) : to ? limits[1] : t('Now')}`;
  }
  const match = /^(\d+)([mhd])$/.exec(range);
  if (!match) return t(PRESET_KEYS[range === 'this_week' ? 'week' : range] ?? 'RangeAll');
  return PRESETS.includes(range) ? t(`Range${range}`) : t('LastAmount', { amount: match[1], unit: t(UNIT_KEYS[match[2]]) });
}

/** Turns a length of time into the notation of relative ranges, such as "15m", when it is a round one. */
function toRelativeRange(milliseconds: number): string | null {
  const minutes = Math.round(milliseconds / 60_000);
  if (minutes < 1 || Math.abs(milliseconds - minutes * 60_000) > 2000) return null;
  if (minutes % 1440 === 0) return `${minutes / 1440}d`;
  return minutes % 60 === 0 ? `${minutes / 60}h` : `${minutes}m`;
}

export const TimeRangePicker: React.FC<{ filters: GlobalFilterState; onChange: (filters: GlobalFilterState) => void }> = ({ filters, onChange }) => {
  const { t, dir } = usePrefs();
  const [open, setOpen] = useState(false);
  const [amount, setAmount] = useState('45');
  const [unit, setUnit] = useState('m');
  const [draft, setDraft] = useState({ from: '', to: '' });
  const [recent, setRecent] = useState(readRecent);
  const anchor = useRef<HTMLButtonElement | null>(null);

  const getBounds = () => {
    const { fromUtc, toUtc } = resolveFilterBounds(filters);
    const to = toUtc ? new Date(toUtc) : new Date();
    return { from: fromUtc ? new Date(fromUtc) : new Date(to.getTime() - 900_000), to };
  };

  const show = () => {
    const { from, to } = getBounds();
    setDraft({ from: toInputTime(from), to: toInputTime(to) });
    setOpen(true);
  };

  const select = (value: RangeValue, remember = false) => {
    setOpen(false);
    onChange({ ...filters, ...value });
    if (!remember) return;
    const next = [value, ...recent.filter((r) => r.range !== value.range || r.from !== value.from || r.to !== value.to)].slice(0, MAX_RECENT);
    setRecent(next);
    try {
      localStorage.setItem(RECENT_KEY, JSON.stringify(next));
    } catch {
      // The list of recent ranges is a convenience only.
    }
  };

  const applyRelative = () => {
    const value = Math.floor(Number(amount));
    if (value > 0) select({ range: `${Math.min(MAX_AMOUNT[unit], value)}${unit}`, from: '', to: '' }, true);
  };

  const from = parseInputTime(draft.from);
  const to = parseInputTime(draft.to);
  const isValid = from !== null && to !== null && from < to;
  const applyAbsolute = () => {
    if (isValid) select({ range: 'custom', from: from.toISOString(), to: to.toISOString() }, true);
  };

  const isLive = isLiveRange(filters);
  const shift = (direction: -1 | 1) => {
    const { from: start, to: end } = getBounds();
    const span = end.getTime() - start.getTime();
    const nextEnd = end.getTime() + direction * span;
    const relative = toRelativeRange(span);
    // Stepping forward ends at "now", and from there the view moves on with time.
    if (nextEnd >= Date.now() - 5000 && relative) {
      onChange({ ...filters, range: relative, from: '', to: '' });
      return;
    }
    const clampedEnd = Math.min(nextEnd, Date.now());
    onChange({ ...filters, range: 'custom', from: new Date(clampedEnd - span).toISOString(), to: new Date(clampedEnd).toISOString() });
  };

  const [Back, Forward] = dir === 'rtl' ? [ChevronRight, ChevronLeft] : [ChevronLeft, ChevronRight];
  const stepClass = 'flex h-full w-7 shrink-0 items-center justify-center text-ink-secondary transition-colors hover:bg-surface-3 hover:text-ink-primary disabled:pointer-events-none disabled:opacity-35';
  const Icon = filters.range === 'custom' ? Calendar : Clock;

  return (
    <div className="flex h-8 min-w-0 items-stretch overflow-hidden rounded-lg border border-borderc-subtle bg-surface-2">
      <button type="button" disabled={filters.range === 'all'} onClick={() => shift(-1)} title={t('StepBack')} aria-label={t('StepBack')} className={stepClass}>
        <Back className="h-3.5 w-3.5" />
      </button>
      <button
        ref={anchor}
        type="button"
        onClick={() => (open ? setOpen(false) : show())}
        aria-expanded={open}
        aria-haspopup="dialog"
        className="flex min-w-0 items-center gap-2 border-x border-borderc-subtle px-2.5 text-xs font-medium text-ink-primary transition-colors hover:bg-surface-3"
      >
        <Icon className="h-3.5 w-3.5 shrink-0 text-ink-muted" aria-hidden />
        <span className="truncate tabular-nums">{formatRangeLabel(filters, t)}</span>
        <ChevronDown className={`h-3.5 w-3.5 shrink-0 text-ink-muted transition-transform ${open ? 'rotate-180' : ''}`} aria-hidden />
      </button>
      <button type="button" disabled={isLive} onClick={() => shift(1)} title={t('StepForward')} aria-label={t('StepForward')} className={stepClass}>
        <Forward className="h-3.5 w-3.5" />
      </button>

      <Popover open={open} onClose={() => setOpen(false)} anchor={anchor} align="end" width={560} role="dialog" label={t('TimeRange')}>
        <div className="grid sm:grid-cols-[13rem_1fr]">
          <div className="border-b border-borderc-subtle p-2 sm:border-e sm:border-b-0">
            <div className="grid grid-cols-2 gap-0.5 sm:grid-cols-1">
              {PRESETS.map((preset) => (
                <button
                  key={preset}
                  type="button"
                  aria-pressed={filters.range === preset}
                  onClick={() => select({ range: preset, from: '', to: '' })}
                  className={`rounded-md px-2.5 py-1.5 text-start text-xs transition-colors ${filters.range === preset ? 'bg-brand-soft font-semibold text-brand' : 'text-ink-primary hover:bg-surface-2'}`}
                >
                  {formatRangeLabel({ range: preset, from: '', to: '' }, t)}
                </button>
              ))}
            </div>
          </div>

          <div className="flex min-w-0 flex-col gap-5 p-4">
            <form
              onSubmit={(event) => {
                event.preventDefault();
                applyAbsolute();
              }}
              className="space-y-3"
            >
              <div className="flex items-center justify-between gap-2">
                <span className="text-xs font-semibold">{t('AbsoluteRange')}</span>
                <span className="text-2xs text-ink-muted">{t('TimeZoneLabel', { zone: getTimeZoneLabel() })}</span>
              </div>
              <label className="block space-y-1">
                <span className="rl-label">{t('From')}</span>
                <input type="datetime-local" step={1} value={draft.from} onChange={(e) => setDraft({ ...draft, from: e.target.value })} className="rl-input w-full" />
              </label>
              <div className="space-y-1">
                <div className="flex items-center justify-between">
                  <label htmlFor="rl-range-to" className="rl-label">
                    {t('ToLabel')}
                  </label>
                  <button type="button" onClick={() => setDraft({ ...draft, to: toInputTime(new Date()) })} className="text-2xs font-medium text-brand hover:underline">
                    {t('SetToNow')}
                  </button>
                </div>
                <input id="rl-range-to" type="datetime-local" step={1} value={draft.to} onChange={(e) => setDraft({ ...draft, to: e.target.value })} className="rl-input w-full" />
              </div>
              <div className="flex min-h-8 items-center justify-between gap-3">
                <span className={`text-2xs ${isValid ? 'text-ink-muted' : 'text-crit-ink'}`}>
                  {isValid ? `${t('ColDuration')}: ${formatUptime((to.getTime() - from.getTime()) / 1000)}` : t('InvalidRange')}
                </span>
                <button type="submit" disabled={!isValid} className="rl-btn-primary">
                  {t('Apply')}
                </button>
              </div>
            </form>

            <form
              onSubmit={(event) => {
                event.preventDefault();
                applyRelative();
              }}
              className="space-y-2 border-t border-borderc-subtle pt-4"
            >
              <span className="text-xs font-semibold">{t('RelativeRange')}</span>
              <div className="flex items-center gap-2">
                <input type="number" min={1} max={MAX_AMOUNT[unit]} value={amount} onChange={(e) => setAmount(e.target.value)} aria-label={t('RelativeRange')} className="rl-input w-20" />
                <SelectDropdown
                  className="min-w-0 flex-1"
                  value={unit}
                  onChange={setUnit}
                  options={Object.entries(UNIT_KEYS).map(([value, key]) => ({ value, label: t(key) }))}
                  ariaLabel={t('RelativeRange')}
                  minMenuWidth={120}
                />
                <button type="submit" className="rl-btn">
                  {t('Apply')}
                </button>
              </div>
            </form>

            {recent.length > 0 && (
              <div className="border-t border-borderc-subtle pt-3">
                <div className="mb-1 flex items-center gap-1.5 text-2xs font-medium text-ink-muted">
                  <History className="h-3 w-3" aria-hidden />
                  {t('RecentlyUsed')}
                </div>
                {recent.map((entry) => (
                  <button
                    key={`${entry.range}|${entry.from}|${entry.to}`}
                    type="button"
                    onClick={() => select(entry)}
                    className="group flex w-full items-center justify-between gap-2 rounded-md px-2 py-1.5 text-start text-xs text-ink-secondary tabular-nums hover:bg-surface-2 hover:text-ink-primary"
                  >
                    <span className="truncate">{formatRangeLabel(entry, t)}</span>
                    <ArrowRight className="h-3 w-3 shrink-0 opacity-0 group-hover:opacity-100 rtl:rotate-180" aria-hidden />
                  </button>
                ))}
              </div>
            )}
          </div>
        </div>
      </Popover>
    </div>
  );
};
