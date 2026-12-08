import React, { useEffect, useRef, useState } from 'react';
import { Check, ChevronDown, Timer } from 'lucide-react';
import { usePrefs } from '../lib/i18n';
import { SelectDropdown } from './SelectDropdown';

interface AutoRefreshPickerProps {
  valueMs: number;
  onChangeMs: (ms: number) => void;
}

const PRESETS: Array<{ ms: number; labelKey?: string; label?: string; badge?: string }> = [
  { ms: 0, labelKey: 'Off' },
  { ms: 2_000, label: '2s', badge: 'LIVE' },
  { ms: 5_000, label: '5s', badge: 'LIVE' },
  { ms: 10_000, label: '10s' },
  { ms: 30_000, label: '30s' },
  { ms: 60_000, label: '1m' },
];

function formatAutoLabel(ms: number, t: (k: string, fb?: string) => string): string {
  if (!ms || ms <= 0) return t('Off');
  if (ms < 60_000) return `${Math.round(ms / 1000)}s`;
  if (ms % 3_600_000 === 0) return `${ms / 3_600_000}h`;
  return `${Math.round(ms / 60_000)}m`;
}

export const AutoRefreshPicker: React.FC<AutoRefreshPickerProps> = ({ valueMs, onChangeMs }) => {
  const { t } = usePrefs();
  const [open, setOpen] = useState(false);
  const [customAmount, setCustomAmount] = useState<number>(5);
  const [customUnit, setCustomUnit] = useState<'m' | 'h'>('m');
  const rootRef = useRef<HTMLDivElement | null>(null);

  useEffect(() => {
    if (!open) return;
    const onDown = (e: MouseEvent) => {
      const target = e.target as Element | null;
      if (target?.closest('[data-rl-portal]')) return;
      if (rootRef.current && !rootRef.current.contains(target)) setOpen(false);
    };
    const onEsc = (e: KeyboardEvent) => {
      if (e.key === 'Escape') setOpen(false);
    };
    document.addEventListener('mousedown', onDown);
    document.addEventListener('keydown', onEsc);
    return () => {
      document.removeEventListener('mousedown', onDown);
      document.removeEventListener('keydown', onEsc);
    };
  }, [open]);

  const applyCustom = () => {
    const maxVal = customUnit === 'h' ? 24 : 1440;
    const safeVal = Math.max(1, Math.min(maxVal, Math.floor(customAmount || 1)));
    const nextMs = safeVal * (customUnit === 'h' ? 3_600_000 : 60_000);
    onChangeMs(nextMs);
    setOpen(false);
  };

  const isActive = valueMs > 0;

  return (
    <div className="relative" ref={rootRef}>
      <button
        type="button"
        onClick={() => setOpen((o) => !o)}
        aria-label={t('AutoRefresh')}
        aria-expanded={open}
        className={`inline-flex h-8 items-center gap-1.5 rounded-lg border px-2.5 text-xs font-medium transition-all select-none ${open
            ? 'border-brand bg-surface-2 text-ink-primary ring-2 ring-brand/20'
            : isActive
              ? 'border-emerald-500/40 bg-emerald-500/10 text-emerald-600 dark:text-emerald-400 hover:border-emerald-500/60'
              : 'border-borderc-subtle bg-surface-2 text-ink-primary hover:border-borderc-strong hover:bg-surface-3/80'
          }`}
      >
        <Timer className={`h-3.5 w-3.5 ${isActive ? 'text-emerald-500 dark:text-emerald-400' : 'text-ink-muted'}`} />
        <span className="tabular-nums">
          {t('AutoRefresh')}: {formatAutoLabel(valueMs, t)}
        </span>
        {isActive && <span className="h-1.5 w-1.5 rounded-full bg-emerald-500 rl-live-dot" />}
        <ChevronDown className={`h-3.5 w-3.5 text-ink-muted transition-transform ${open ? 'rotate-180 text-brand' : ''}`} />
      </button>

      {open && (
        <div className="rl-popover-in absolute end-0 top-10 z-50 w-72 max-w-[calc(100vw-1rem)] rounded-xl border border-borderc-strong bg-surface-1 shadow-elevated overflow-hidden">
          <div className="border-b border-borderc-subtle bg-surface-2/60 px-3 py-2 text-[10px] font-semibold uppercase tracking-wider text-ink-muted">
            {t('RefreshIntervalLabel')}
          </div>

          {/* Preset Grid */}
          <div className="grid grid-cols-3 gap-1.5 p-2.5">
            {PRESETS.map((p) => {
              const selected = valueMs === p.ms;
              return (
                <button
                  key={p.ms}
                  type="button"
                  onClick={() => {
                    onChangeMs(p.ms);
                    setOpen(false);
                  }}
                  className={`flex items-center justify-between rounded-lg border px-2.5 py-1.5 text-xs font-medium transition-all ${selected
                      ? 'border-brand/50 bg-brand-soft text-brand font-semibold'
                      : 'border-borderc-subtle bg-surface-2/50 text-ink-primary hover:bg-surface-2 hover:border-borderc-strong'
                    }`}
                >
                  <span className="tabular-nums">{p.label ?? t(p.labelKey!)}</span>
                  {selected && <Check className="h-3 w-3 shrink-0 text-brand" />}
                </button>
              );
            })}
          </div>

          {/* Custom Minutes / Hours Builder */}
          <div className="border-t border-borderc-subtle bg-surface-2/30 p-3 space-y-2">
            <div className="text-[10px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('CustomInterval')}
            </div>
            <div className="flex items-center gap-1.5">
              <input
                type="number"
                min={1}
                max={customUnit === 'h' ? 24 : 1440}
                value={customAmount}
                onChange={(e) => setCustomAmount(Number(e.target.value))}
                onKeyDown={(e) => {
                  if (e.key === 'Enter') applyCustom();
                }}
                className="rl-input w-20 font-mono"
              />
              <SelectDropdown
                size="md"
                searchable={false}
                value={customUnit}
                onChange={(v) => setCustomUnit(v as 'm' | 'h')}
                options={[
                  { value: 'm', label: t('TimeUnitMinutes') },
                  { value: 'h', label: t('TimeUnitHours') },
                ]}
                className="flex-1"
                minMenuWidth={120}
              />
            </div>
            <div className="flex justify-end pt-0.5">
              <button type="button" className="rl-btn-primary h-7 px-3 text-[11px]" onClick={applyCustom}>
                {t('Apply')}
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  );
};
