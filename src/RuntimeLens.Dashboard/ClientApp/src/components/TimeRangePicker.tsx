import React, { useEffect, useMemo, useRef, useState } from 'react';
import {
  Calendar,
  ChevronDown,
  ChevronLeft,
  ChevronRight,
  Clock,
  History,
} from 'lucide-react';
import type { GlobalFilterState } from '../types';
import {
  getDefaultTimeRange,
  resolveFilterBounds,
  toDatetimeLocalValue,
} from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { SelectDropdown } from './SelectDropdown';

interface TimeRangePickerProps {
  filters: GlobalFilterState;
  onChangeFilters: (next: GlobalFilterState) => void;
}

interface RecentRangeEntry {
  range: string;
  from: string;
  to: string;
  label: string;
}

const RECENT_STORAGE_KEY = 'runtimelens.recentTimeRanges';

const QUICK_PRESETS: Array<{ id: string; key: string }> = [
  { id: '5m', key: 'Range5m' },
  { id: '15m', key: 'Range15m' },
  { id: '30m', key: 'Range30m' },
  { id: '1h', key: 'Range1h' },
  { id: '3h', key: 'Range3h' },
  { id: '6h', key: 'Range6h' },
  { id: '12h', key: 'Range12h' },
  { id: '24h', key: 'Range24h' },
  { id: '7d', key: 'Range7d' },
  { id: '30d', key: 'Range30d' },
  { id: 'today', key: 'RangeToday' },
  { id: 'yesterday', key: 'RangeYesterday' },
  { id: 'week', key: 'RangeThisWeek' },
  { id: 'all', key: 'RangeAll' },
];

function formatCompactDate(val: string): string {
  const d = new Date(val);
  if (Number.isNaN(d.getTime())) return val;
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
}

function formatSpanDuration(ms: number): string {
  const mins = Math.round(ms / 60_000);
  if (mins < 60) return `${mins}m`;
  const hrs = Math.floor(mins / 60);
  const remM = mins % 60;
  if (hrs < 48) return remM > 0 ? `${hrs}h ${remM}m` : `${hrs}h`;
  const days = Math.floor(hrs / 24);
  const remH = hrs % 24;
  return remH > 0 ? `${days}d ${remH}h` : `${days}d`;
}

export function formatRangeLabel(filters: GlobalFilterState, t: (k: string, fb?: string) => string): string {
  if (filters.range === 'custom') {
    if (filters.from && filters.to) {
      return `${formatCompactDate(filters.from)} → ${formatCompactDate(filters.to)}`;
    }
    return t('AbsoluteRange');
  }

  const preset = QUICK_PRESETS.find((p) => p.id === filters.range);
  if (preset) return t(preset.key);

  const match = /^(\d+)([mhd])$/.exec(filters.range || '');
  if (match) {
    const unitKey =
      match[2] === 'm' ? 'TimeUnitMinutes' : match[2] === 'h' ? 'TimeUnitHours' : 'TimeUnitDays';
    return `${t('LastLabel')} ${match[1]} ${t(unitKey)}`;
  }

  return t('Range15m');
}

export const TimeRangePicker: React.FC<TimeRangePickerProps> = ({ filters, onChangeFilters }) => {
  const { t, dir } = usePrefs();
  const [open, setOpen] = useState(false);
  const [tab, setTab] = useState<'quick' | 'relative' | 'absolute'>('quick');
  const [relAmount, setRelAmount] = useState<number>(45);
  const [relUnit, setRelUnit] = useState<'m' | 'h' | 'd'>('m');
  const [draftFrom, setDraftFrom] = useState<string>('');
  const [draftTo, setDraftTo] = useState<string>('');
  const [recent, setRecent] = useState<RecentRangeEntry[]>(() => {
    try {
      const raw = localStorage.getItem(RECENT_STORAGE_KEY);
      return raw ? (JSON.parse(raw) as RecentRangeEntry[]).slice(0, 4) : [];
    } catch {
      return [];
    }
  });

  const containerRef = useRef<HTMLDivElement | null>(null);

  useEffect(() => {
    const onOutside = (e: MouseEvent) => {
      const target = e.target as Element | null;
      if (target?.closest('[data-rl-portal]')) return;
      if (containerRef.current && !containerRef.current.contains(target)) {
        setOpen(false);
      }
    };
    const onEsc = (e: KeyboardEvent) => {
      if (e.key === 'Escape') setOpen(false);
    };
    document.addEventListener('mousedown', onOutside);
    document.addEventListener('keydown', onEsc);
    return () => {
      document.removeEventListener('mousedown', onOutside);
      document.removeEventListener('keydown', onEsc);
    };
  }, []);

  const pushRecent = (entry: RecentRangeEntry) => {
    setRecent((prev) => {
      const next = [
        entry,
        ...prev.filter((x) => !(x.range === entry.range && x.from === entry.from && x.to === entry.to)),
      ].slice(0, 4);
      try {
        localStorage.setItem(RECENT_STORAGE_KEY, JSON.stringify(next));
      } catch {
        // ignore
      }
      return next;
    });
  };

  const openPopover = () => {
    const bounds = resolveFilterBounds(filters);
    const now = new Date();
    const fromDate = bounds.fromUtc ? new Date(bounds.fromUtc) : new Date(now.getTime() - 15 * 60_000);
    const toDate = bounds.toUtc ? new Date(bounds.toUtc) : now;
    setDraftFrom(filters.range === 'custom' && filters.from ? filters.from : toDatetimeLocalValue(fromDate));
    setDraftTo(filters.range === 'custom' && filters.to ? filters.to : toDatetimeLocalValue(toDate));
    setTab(filters.range === 'custom' ? 'absolute' : 'quick');
    setOpen((o) => !o);
  };

  const selectPreset = (presetId: string) => {
    onChangeFilters({ ...filters, range: presetId, from: '', to: '' });
    setOpen(false);
  };

  const applyRelative = () => {
    const safeAmount = Math.max(1, Math.min(relUnit === 'm' ? 10080 : relUnit === 'h' ? 720 : 365, Math.floor(relAmount || 15)));
    const code = `${safeAmount}${relUnit}`;
    const next: GlobalFilterState = { ...filters, range: code, from: '', to: '' };
    onChangeFilters(next);
    pushRecent({ range: code, from: '', to: '', label: formatRangeLabel(next, t) });
    setOpen(false);
  };

  const validation = useMemo(() => {
    if (!draftFrom || !draftTo) return { valid: false, spanMs: 0, error: '' };
    const f = new Date(draftFrom).getTime();
    const to = new Date(draftTo).getTime();
    if (Number.isNaN(f) || Number.isNaN(to)) return { valid: false, spanMs: 0, error: '' };
    if (f >= to) return { valid: false, spanMs: 0, error: t('InvalidRange') };
    return { valid: true, spanMs: to - f, error: '' };
  }, [draftFrom, draftTo, t]);

  const applyAbsolute = () => {
    if (!validation.valid) return;
    const next: GlobalFilterState = { ...filters, range: 'custom', from: draftFrom, to: draftTo };
    onChangeFilters(next);
    pushRecent({
      range: 'custom',
      from: draftFrom,
      to: draftTo,
      label: `${formatCompactDate(draftFrom)} → ${formatCompactDate(draftTo)}`,
    });
    setOpen(false);
  };

  // Kibana-style window stepping (shift active window backward or forward by its duration)
  const canStep = filters.range !== 'all';
  const shiftWindow = (direction: -1 | 1) => {
    const bounds = resolveFilterBounds(filters);
    const now = Date.now();
    const fromMs = bounds.fromUtc ? new Date(bounds.fromUtc).getTime() : now - 15 * 60_000;
    const toMs = bounds.toUtc ? new Date(bounds.toUtc).getTime() : now;
    const span = Math.max(60_000, toMs - fromMs);

    let nextFrom = fromMs + direction * span;
    let nextTo = toMs + direction * span;

    // If stepping forward reaches or passes now, snap back cleanly to the relative preset
    if (direction > 0 && nextTo >= now - 5_000) {
      if (filters.range !== 'custom') {
        onChangeFilters({ ...filters });
        return;
      }
      nextTo = now;
      nextFrom = now - span;
    }

    onChangeFilters({
      ...filters,
      range: 'custom',
      from: toDatetimeLocalValue(new Date(nextFrom)),
      to: toDatetimeLocalValue(new Date(nextTo)),
    });
  };

  const activeLabel = formatRangeLabel(filters, t);
  const defaultRange = getDefaultTimeRange();

  return (
    <div className="relative flex items-center" ref={containerRef}>
      <div className="flex items-center rounded-lg border border-borderc-subtle bg-surface-2 shadow-sm">
        {/* Step Backward */}
        <button
          type="button"
          disabled={!canStep}
          onClick={() => shiftWindow(-1)}
          title={t('StepBack')}
          className="flex h-8 w-7 items-center justify-center border-e border-borderc-subtle text-ink-secondary hover:bg-surface-3 hover:text-ink-primary disabled:opacity-35 transition-colors rounded-s-lg"
        >
          <ChevronLeft className={`h-3.5 w-3.5 ${dir === 'rtl' ? 'rotate-180' : ''}`} />
        </button>

        {/* Main Picker Trigger */}
        <button
          type="button"
          onClick={openPopover}
          className="flex h-8 items-center gap-2 px-2.5 text-xs font-medium text-ink-primary hover:bg-surface-3/60 transition-colors max-w-[290px]"
        >
          {filters.range === 'custom' ? (
            <Calendar className="h-3.5 w-3.5 shrink-0 text-brand" />
          ) : (
            <Clock className="h-3.5 w-3.5 shrink-0 text-brand" />
          )}
          <span className="truncate tabular-nums">{activeLabel}</span>
          <ChevronDown className={`h-3 w-3 shrink-0 text-ink-muted transition-transform ${open ? 'rotate-180' : ''}`} />
        </button>

        {/* Step Forward */}
        <button
          type="button"
          disabled={!canStep}
          onClick={() => shiftWindow(1)}
          title={t('StepForward')}
          className="flex h-8 w-7 items-center justify-center border-s border-borderc-subtle text-ink-secondary hover:bg-surface-3 hover:text-ink-primary disabled:opacity-35 transition-colors rounded-e-lg"
        >
          <ChevronRight className={`h-3.5 w-3.5 ${dir === 'rtl' ? 'rotate-180' : ''}`} />
        </button>
      </div>

      {/* Kibana-style Super Date Picker Popover */}
      {open && (
        <div className="rl-popover-in absolute end-0 top-10 z-50 w-[340px] sm:w-[420px] max-w-[calc(100vw-1rem)] rounded-xl border border-borderc-strong bg-surface-1 shadow-elevated overflow-hidden">
          {/* Mode Tabs */}
          <div className="grid grid-cols-3 border-b border-borderc-subtle bg-surface-2/60 p-1 gap-1">
            {[
              { id: 'quick' as const, label: t('QuickSelect') },
              { id: 'relative' as const, label: t('RelativeRange') },
              { id: 'absolute' as const, label: t('AbsoluteRange') },
            ].map((tb) => (
              <button
                key={tb.id}
                type="button"
                onClick={() => setTab(tb.id)}
                className={`rounded-lg py-1.5 text-[11px] font-semibold transition-all ${tab === tb.id
                  ? 'bg-brand text-white shadow-sm'
                  : 'text-ink-secondary hover:text-ink-primary hover:bg-surface-3/60'
                  }`}
              >
                {tb.label}
              </button>
            ))}
          </div>

          <div className="p-3.5 space-y-3.5">
            {tab === 'quick' && (
              <>
                <div>
                  <div className="mb-2 text-[10px] font-semibold uppercase tracking-wider text-ink-muted">
                    {t('CommonlyUsed')}
                  </div>
                  <div className="grid grid-cols-2 gap-1.5">
                    {QUICK_PRESETS.map((p) => {
                      const active = filters.range === p.id;
                      const isDefault = p.id === defaultRange;
                      return (
                        <button
                          key={p.id}
                          type="button"
                          onClick={() => selectPreset(p.id)}
                          className={`flex items-center justify-between rounded-lg border px-2.5 py-1.5 text-start text-xs transition-all ${active
                            ? 'border-brand/50 bg-brand-soft text-brand font-semibold'
                            : 'border-borderc-subtle bg-surface-2/50 text-ink-primary hover:bg-surface-2 hover:border-borderc-strong'
                            }`}
                        >
                          <span className="truncate">{t(p.key)}</span>
                          {isDefault && (
                            <span className="ms-1 rounded bg-surface-3 px-1 py-0.5 text-[9px] font-mono text-ink-muted">
                              DEF
                            </span>
                          )}
                        </button>
                      );
                    })}
                  </div>
                </div>

                {recent.length > 0 && (
                  <div className="border-t border-borderc-subtle pt-3">
                    <div className="mb-1.5 flex items-center gap-1.5 text-[10px] font-semibold uppercase tracking-wider text-ink-muted">
                      <History className="h-3 w-3" />
                      {t('RecentlyUsed')}
                    </div>
                    <div className="space-y-1">
                      {recent.map((r, idx) => (
                        <button
                          key={idx}
                          type="button"
                          onClick={() => {
                            onChangeFilters({ ...filters, range: r.range, from: r.from, to: r.to });
                            setOpen(false);
                          }}
                          className="flex w-full items-center justify-between rounded-lg px-2.5 py-1.5 text-start font-mono text-[11px] text-ink-secondary hover:bg-surface-2 hover:text-ink-primary transition-colors"
                        >
                          <span className="truncate">{r.label}</span>
                        </button>
                      ))}
                    </div>
                  </div>
                )}
              </>
            )}

            {tab === 'relative' && (
              <div className="space-y-3">
                <div className="text-xs font-medium text-ink-secondary">{t('RelativeRange')}</div>
                <div className="flex items-center gap-2">
                  <span className="text-xs font-medium text-ink-muted shrink-0">{t('LastLabel')}</span>
                  <input
                    type="number"
                    min={1}
                    max={10080}
                    value={relAmount}
                    onChange={(e) => setRelAmount(Number(e.target.value))}
                    className="rl-input w-24 font-mono"
                  />
                  <SelectDropdown
                    size="md"
                    searchable={false}
                    value={relUnit}
                    onChange={(v) => setRelUnit(v as 'm' | 'h' | 'd')}
                    options={[
                      { value: 'm', label: t('TimeUnitMinutes') },
                      { value: 'h', label: t('TimeUnitHours') },
                      { value: 'd', label: t('TimeUnitDays') },
                    ]}
                    className="flex-1"
                    minMenuWidth={150}
                  />
                </div>
                <div className="flex justify-end gap-2 pt-1">
                  <button type="button" className="rl-btn" onClick={() => setOpen(false)}>
                    {t('Cancel')}
                  </button>
                  <button type="button" className="rl-btn-primary" onClick={applyRelative}>
                    {t('Apply')}
                  </button>
                </div>
              </div>
            )}

            {tab === 'absolute' && (
              <div className="space-y-3">
                <div className="space-y-2.5">
                  <label className="block space-y-1">
                    <span className="text-[11px] font-medium text-ink-muted">{t('From')}</span>
                    <input
                      type="datetime-local"
                      value={draftFrom}
                      onChange={(e) => setDraftFrom(e.target.value)}
                      className="rl-input w-full font-mono"
                    />
                  </label>

                  <label className="block space-y-1">
                    <div className="flex items-center justify-between">
                      <span className="text-[11px] font-medium text-ink-muted">{t('ToLabel')}</span>
                      <button
                        type="button"
                        onClick={() => setDraftTo(toDatetimeLocalValue(new Date()))}
                        className="text-[11px] font-medium text-brand hover:underline"
                      >
                        {t('SetToNow')}
                      </button>
                    </div>
                    <input
                      type="datetime-local"
                      value={draftTo}
                      onChange={(e) => setDraftTo(e.target.value)}
                      className="rl-input w-full font-mono"
                    />
                  </label>
                </div>

                {validation.error ? (
                  <div className="rounded-lg border border-rose-500/35 bg-rose-500/10 px-2.5 py-1.5 text-[11px] text-rose-700 dark:text-rose-400">
                    {validation.error}
                  </div>
                ) : validation.valid ? (
                  <div className="flex items-center justify-between rounded-lg bg-surface-2 px-2.5 py-1.5 text-[11px] text-ink-secondary">
                    <span>{t('ColDuration')}</span>
                    <strong className="font-mono text-ink-primary">{formatSpanDuration(validation.spanMs)}</strong>
                  </div>
                ) : null}

                <div className="flex justify-end gap-2 pt-1">
                  <button type="button" className="rl-btn" onClick={() => setOpen(false)}>
                    {t('Cancel')}
                  </button>
                  <button
                    type="button"
                    disabled={!validation.valid}
                    className="rl-btn-primary"
                    onClick={applyAbsolute}
                  >
                    {t('Apply')}
                  </button>
                </div>
              </div>
            )}
          </div>
        </div>
      )}
    </div>
  );
};
