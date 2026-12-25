import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Check, ChevronDown, Search, X } from 'lucide-react';
import { includesText, text } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { Popover } from './Popover';

export interface SelectOption {
  value: string;
  label: string;
  description?: string;
  badge?: string;
  icon?: React.ReactNode;
  disabled?: boolean;
}

interface SelectDropdownProps {
  value: string;
  options: SelectOption[];
  onChange: (value: string) => void;
  placeholder?: string;
  icon?: React.ReactNode;
  searchable?: boolean;
  searchPlaceholder?: string;
  clearable?: boolean;
  emptyValue?: string;
  size?: 'sm' | 'md';
  mono?: boolean;
  activeHighlight?: boolean;
  align?: 'start' | 'end';
  minMenuWidth?: number;
  className?: string;
  buttonClassName?: string;
  ariaLabel?: string;
  disabled?: boolean;
}

export const SelectDropdown: React.FC<SelectDropdownProps> = ({
  value,
  options,
  onChange,
  placeholder,
  icon,
  searchable,
  searchPlaceholder,
  clearable = false,
  emptyValue = '',
  size = 'md',
  mono = false,
  activeHighlight = false,
  align = 'start',
  minMenuWidth = 180,
  className = '',
  buttonClassName = '',
  ariaLabel,
  disabled = false,
}) => {
  const { t } = usePrefs();
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const [highlighted, setHighlighted] = useState(0);
  const trigger = useRef<HTMLButtonElement | null>(null);
  const search = useRef<HTMLInputElement | null>(null);
  const list = useRef<HTMLDivElement | null>(null);

  const isSearchable = searchable ?? options.length > 8;
  const selected = options.find((o) => o.value === value);
  // A value from a shared address may be missing in the current options and still has to be visible.
  const caption = selected?.label ?? (value !== emptyValue ? value : (placeholder ?? t('SelectPlaceholder')));
  const visible = useMemo(
    () => (query.trim() ? options.filter((o) => [o.label, o.value, o.description, o.badge].some((part) => includesText(part, query))) : options),
    [options, query]
  );

  const show = () => {
    setQuery('');
    setHighlighted(Math.max(0, options.findIndex((o) => o.value === value)));
    setOpen(true);
  };
  const pick = (option: SelectOption | undefined) => {
    if (!option || option.disabled) return;
    setOpen(false);
    trigger.current?.focus();
    if (option.value !== value) onChange(option.value);
  };

  useEffect(() => {
    if (open && isSearchable) search.current?.focus();
  }, [open, isSearchable]);

  useEffect(() => {
    list.current?.querySelector('[data-highlighted]')?.scrollIntoView({ block: 'nearest' });
  }, [highlighted, open]);

  const onKeyDown = (event: React.KeyboardEvent) => {
    if (!open) {
      if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
        event.preventDefault();
        show();
      }
      return;
    }
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      const step = event.key === 'ArrowDown' ? 1 : -1;
      if (visible.length > 0) setHighlighted((i) => (i + step + visible.length) % visible.length);
    } else if (event.key === 'Enter') {
      event.preventDefault();
      pick(visible[highlighted]);
    } else if (event.key === 'Tab') {
      setOpen(false);
    }
  };

  const isActive = activeHighlight && value !== emptyValue;
  const canClear = clearable && value !== emptyValue && !disabled;
  const sizeClass = size === 'sm' ? 'h-7 px-2.5 text-2xs' : 'h-8 px-2.5 text-xs';
  const stateClass = open
    ? 'border-brand bg-surface-2 text-ink-primary'
    : isActive
      ? 'border-brand/45 bg-brand-soft text-brand hover:border-brand/70'
      : 'border-borderc-subtle bg-surface-2 text-ink-primary hover:border-borderc-strong hover:bg-surface-3';

  return (
    <div className={`relative inline-flex min-w-0 ${className}`} onKeyDown={onKeyDown}>
      <button
        ref={trigger}
        type="button"
        disabled={disabled}
        aria-label={ariaLabel ? `${ariaLabel}: ${caption}` : undefined}
        aria-haspopup="listbox"
        aria-expanded={open}
        onClick={() => (open ? setOpen(false) : show())}
        className={`inline-flex w-full min-w-0 items-center gap-1.5 rounded-lg border font-medium transition-colors select-none disabled:pointer-events-none disabled:opacity-45 ${sizeClass} ${canClear ? 'pe-11' : 'pe-7'} ${stateClass} ${buttonClassName}`}
      >
        {(selected?.icon ?? icon) && <span className={`shrink-0 ${isActive ? '' : 'text-ink-muted'}`}>{selected?.icon ?? icon}</span>}
        <span className={`min-w-0 truncate ${mono ? 'font-mono' : ''}`} title={caption}>
          {caption}
        </span>
        {selected?.badge && <span className="shrink-0 rounded bg-surface-3 px-1 text-[0.625rem] font-semibold text-ink-muted">{selected.badge}</span>}
        <ChevronDown className={`absolute end-2 h-3.5 w-3.5 shrink-0 text-ink-muted transition-transform ${open ? 'rotate-180' : ''}`} aria-hidden />
      </button>

      {canClear && (
        <button
          type="button"
          onClick={() => {
            setOpen(false);
            onChange(emptyValue);
          }}
          className="absolute end-6 top-1/2 -translate-y-1/2 rounded p-0.5 text-current opacity-70 hover:bg-surface-3 hover:opacity-100"
          aria-label={t('RemoveFilter')}
        >
          <X className="h-3 w-3" />
        </button>
      )}

      <Popover open={open} onClose={() => setOpen(false)} anchor={trigger} align={align} minWidth={minMenuWidth}>
        <div onKeyDown={onKeyDown}>
          {isSearchable && (
            <div className="sticky top-0 z-10 border-b border-borderc-subtle bg-surface-1 p-1.5">
              <div className="relative flex items-center">
                <Search className="pointer-events-none absolute start-2.5 h-3.5 w-3.5 text-ink-muted" aria-hidden />
                <input
                  ref={search}
                  type="text"
                  value={query}
                  onChange={(event) => {
                    setQuery(event.target.value);
                    setHighlighted(0);
                  }}
                  placeholder={searchPlaceholder ?? t('SearchOptions')}
                  aria-label={searchPlaceholder ?? t('SearchOptions')}
                  className="rl-input h-7 w-full ps-8"
                />
              </div>
            </div>
          )}
          <div ref={list} role="listbox" aria-label={ariaLabel} className="max-h-72 overflow-y-auto p-1">
            {visible.length === 0 && <div className="px-3 py-5 text-center text-xs text-ink-muted">{t('NoMatches')}</div>}
            {visible.map((option, index) => {
              const isSelected = option.value === value;
              return (
                <button
                  key={option.value}
                  type="button"
                  role="option"
                  tabIndex={-1}
                  aria-selected={isSelected}
                  data-highlighted={index === highlighted ? '' : undefined}
                  disabled={option.disabled}
                  onMouseMove={() => index !== highlighted && setHighlighted(index)}
                  onClick={() => pick(option)}
                  className={`flex w-full items-center gap-2 rounded-lg px-2.5 py-1.5 text-start text-xs disabled:opacity-40 ${index === highlighted ? 'bg-surface-2' : ''} ${isSelected ? 'font-semibold text-brand' : 'text-ink-primary'}`}
                >
                  {option.icon && <span className="shrink-0">{option.icon}</span>}
                  <span className="min-w-0 flex-1">
                    <span className={`block truncate ${mono ? 'font-mono' : ''}`} title={text(option.label)}>
                      {option.label}
                    </span>
                    {option.description && <span className="block text-2xs leading-snug font-normal text-ink-muted">{option.description}</span>}
                  </span>
                  {option.badge && <span className="shrink-0 rounded bg-surface-3 px-1.5 py-0.5 text-[0.625rem] font-semibold text-ink-muted">{option.badge}</span>}
                  {isSelected && <Check className="h-3.5 w-3.5 shrink-0" />}
                </button>
              );
            })}
          </div>
        </div>
      </Popover>
    </div>
  );
};
