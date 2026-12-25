import React, { useRef, useState } from 'react';
import { ChevronDown, RefreshCw } from 'lucide-react';
import { formatUptime } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { Popover } from './Popover';
import { SelectDropdown } from './SelectDropdown';

const PRESETS_MS = [0, 5_000, 10_000, 30_000, 60_000, 300_000];

interface AutoRefreshPickerProps {
  valueMs: number;
  /** A range that ended in the past does not change, so there is nothing to refresh. */
  isPaused: boolean;
  isRefreshing: boolean;
  onChange: (ms: number) => void;
  onRefresh: () => void;
}

/** Refresh button with the automatic interval next to it. */
export const AutoRefreshPicker: React.FC<AutoRefreshPickerProps> = ({ valueMs, isPaused, isRefreshing, onChange, onRefresh }) => {
  const { t } = usePrefs();
  const [open, setOpen] = useState(false);
  const [amount, setAmount] = useState('15');
  const [unit, setUnit] = useState('60000');
  const anchor = useRef<HTMLButtonElement | null>(null);

  const label = (ms: number) => (ms > 0 ? formatUptime(ms / 1000) : t('Off'));
  const select = (ms: number) => {
    setOpen(false);
    onChange(ms);
  };
  const applyCustom = (event: React.FormEvent) => {
    event.preventDefault();
    const value = Number(amount) * Number(unit);
    if (value >= 1000) select(Math.min(86_400_000, Math.round(value)));
  };

  const isActive = valueMs > 0 && !isPaused;
  const title = isPaused && valueMs > 0 ? t('RefreshPausedHint') : t('RefreshIntervalLabel');

  return (
    <div className="flex h-8 shrink-0 items-stretch overflow-hidden rounded-lg border border-borderc-subtle bg-surface-2">
      <button type="button" onClick={onRefresh} title={t('Refresh')} aria-label={t('Refresh')} className="flex w-8 items-center justify-center text-ink-secondary transition-colors hover:bg-surface-3 hover:text-ink-primary">
        <RefreshCw className={`h-3.5 w-3.5 ${isRefreshing ? 'animate-spin text-brand' : ''}`} />
      </button>
      <button
        ref={anchor}
        type="button"
        onClick={() => setOpen((o) => !o)}
        title={title}
        aria-label={`${t('RefreshIntervalLabel')}: ${label(valueMs)}`}
        aria-expanded={open}
        className={`flex min-w-16 items-center justify-between gap-1.5 border-s border-borderc-subtle px-2.5 text-xs font-medium tabular-nums transition-colors hover:bg-surface-3 ${isActive ? 'text-ok-ink' : 'text-ink-secondary'}`}
      >
        {label(valueMs)}
        <ChevronDown className={`h-3.5 w-3.5 text-ink-muted transition-transform ${open ? 'rotate-180' : ''}`} aria-hidden />
      </button>

      <Popover open={open} onClose={() => setOpen(false)} anchor={anchor} align="end" width={264} role="dialog" label={t('RefreshIntervalLabel')}>
        <div className="space-y-3 p-3">
          <div className="text-xs font-semibold">{t('RefreshIntervalLabel')}</div>
          <div className="grid grid-cols-3 gap-1.5">
            {PRESETS_MS.map((ms) => (
              <button key={ms} type="button" aria-pressed={valueMs === ms} onClick={() => select(ms)} className={`rl-btn px-1 ${valueMs === ms ? 'rl-chip-active font-semibold' : ''}`}>
                {label(ms)}
              </button>
            ))}
          </div>
          <form onSubmit={applyCustom} className="space-y-1.5 border-t border-borderc-subtle pt-3">
            <div className="rl-label">{t('CustomInterval')}</div>
            <div className="flex items-center gap-1.5">
              <input type="number" min={1} value={amount} onChange={(e) => setAmount(e.target.value)} aria-label={t('CustomInterval')} className="rl-input w-16" />
              <SelectDropdown
                className="min-w-0 flex-1"
                value={unit}
                onChange={setUnit}
                options={[
                  { value: '1000', label: t('TimeUnitSeconds') },
                  { value: '60000', label: t('TimeUnitMinutes') },
                  { value: '3600000', label: t('TimeUnitHours') },
                ]}
                minMenuWidth={110}
                ariaLabel={t('CustomInterval')}
              />
              <button type="submit" className="rl-btn">
                {t('Apply')}
              </button>
            </div>
          </form>
        </div>
      </Popover>
    </div>
  );
};
