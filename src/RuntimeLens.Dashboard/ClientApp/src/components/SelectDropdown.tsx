import React, { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { Check, ChevronDown, Search, X } from 'lucide-react';
import { usePrefs } from '../lib/i18n';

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
  size?: 'xs' | 'sm' | 'md';
  mono?: boolean;
  activeHighlight?: boolean;
  align?: 'start' | 'end';
  minMenuWidth?: number;
  className?: string;
  buttonClassName?: string;
  ariaLabel?: string;
  disabled?: boolean;
}

const SIZE_CLASSES: Record<'xs' | 'sm' | 'md', string> = {
  xs: 'h-6 px-2 text-[10px] gap-1 rounded-md',
  sm: 'h-7 px-2.5 text-[11px] gap-1.5 rounded-lg',
  md: 'h-8 px-2.5 text-xs gap-1.5 rounded-lg',
};

export const SelectDropdown: React.FC<SelectDropdownProps> = ({
  value,
  options,
  onChange,
  placeholder = 'Select...',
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
  const { t, dir } = usePrefs();
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const [highlightedIdx, setHighlightedIdx] = useState(0);
  const [menuStyle, setMenuStyle] = useState<React.CSSProperties>({});

  const triggerRef = useRef<HTMLButtonElement | null>(null);
  const menuRef = useRef<HTMLDivElement | null>(null);
  const searchInputRef = useRef<HTMLInputElement | null>(null);

  const isSearchable = searchable ?? options.length >= 6;
  const selectedOption = useMemo(
    () => options.find((o) => o.value === value) ?? null,
    [options, value]
  );

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    if (!q) return options;
    return options.filter(
      (o) =>
        o.label.toLowerCase().includes(q) ||
        o.value.toLowerCase().includes(q) ||
        (o.description && o.description.toLowerCase().includes(q)) ||
        (o.badge && o.badge.toLowerCase().includes(q))
    );
  }, [options, query]);

  // Smart portal placement: auto-flip upward if near bottom of viewport, clamp horizontally
  const updatePosition = () => {
    const trigger = triggerRef.current;
    if (!trigger) return;
    const rect = trigger.getBoundingClientRect();
    const vw = window.innerWidth;
    const vh = window.innerHeight;
    const width = Math.max(rect.width, minMenuWidth);
    const estimatedHeight = Math.min(310, (isSearchable ? 44 : 0) + Math.max(1, filtered.length) * 34 + 16);

    const spaceBelow = vh - rect.bottom - 12;
    const spaceAbove = rect.top - 12;
    const openUpward = spaceBelow < estimatedHeight && spaceAbove > spaceBelow;

    const effectiveAlignEnd = (align === 'end' && dir === 'ltr') || (align === 'start' && dir === 'rtl');
    let left = effectiveAlignEnd ? rect.right - width : rect.left;
    left = Math.max(8, Math.min(left, vw - width - 8));

    setMenuStyle({
      position: 'fixed',
      zIndex: 90,
      width: `${Math.min(width, vw - 16)}px`,
      left: `${left}px`,
      ...(openUpward
        ? { bottom: `${vh - rect.top + 6}px` }
        : { top: `${rect.bottom + 6}px` }),
    });
  };

  useLayoutEffect(() => {
    if (!open) return;
    updatePosition();
    const onScrollOrResize = () => updatePosition();
    window.addEventListener('resize', onScrollOrResize);
    window.addEventListener('scroll', onScrollOrResize, true);
    return () => {
      window.removeEventListener('resize', onScrollOrResize);
      window.removeEventListener('scroll', onScrollOrResize, true);
    };
  }, [open, filtered.length, dir, align, minMenuWidth]);

  useEffect(() => {
    if (!open) {
      setQuery('');
      return;
    }
    const idx = Math.max(
      0,
      filtered.findIndex((o) => o.value === value)
    );
    setHighlightedIdx(idx);
    if (isSearchable) {
      requestAnimationFrame(() => searchInputRef.current?.focus());
    }
  }, [open]);

  useEffect(() => {
    if (!open) return;
    const onPointerDown = (e: MouseEvent) => {
      const target = e.target as Node;
      if (triggerRef.current?.contains(target) || menuRef.current?.contains(target)) return;
      setOpen(false);
    };
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault();
        setOpen(false);
        triggerRef.current?.focus();
      } else if (e.key === 'ArrowDown') {
        e.preventDefault();
        setHighlightedIdx((i) => (filtered.length > 0 ? (i + 1) % filtered.length : 0));
      } else if (e.key === 'ArrowUp') {
        e.preventDefault();
        setHighlightedIdx((i) => (filtered.length > 0 ? (i - 1 + filtered.length) % filtered.length : 0));
      } else if (e.key === 'Enter') {
        const picked = filtered[highlightedIdx];
        if (picked && !picked.disabled) {
          e.preventDefault();
          onChange(picked.value);
          setOpen(false);
          triggerRef.current?.focus();
        }
      }
    };
    document.addEventListener('mousedown', onPointerDown);
    document.addEventListener('keydown', onKeyDown);
    return () => {
      document.removeEventListener('mousedown', onPointerDown);
      document.removeEventListener('keydown', onKeyDown);
    };
  }, [open, filtered, highlightedIdx, onChange]);

  useEffect(() => {
    setHighlightedIdx(0);
  }, [query]);

  const isActiveVal = activeHighlight && value !== emptyValue;
  const showClear = clearable && value !== emptyValue && !disabled;

  return (
    <div className={`relative inline-flex ${className}`}>
      <button
        ref={triggerRef}
        type="button"
        disabled={disabled}
        aria-label={ariaLabel}
        aria-haspopup="listbox"
        aria-expanded={open}
        onClick={() => setOpen((o) => !o)}
        className={`group inline-flex w-full items-center justify-between border font-medium transition-all focus:outline-none focus:ring-2 focus:ring-brand/25 disabled:opacity-45 disabled:pointer-events-none select-none ${
          SIZE_CLASSES[size]
        } ${
          open
            ? 'border-brand bg-surface-2 text-ink-primary ring-2 ring-brand/20'
            : isActiveVal
            ? 'border-brand/45 bg-brand-soft text-brand hover:border-brand/70'
            : 'border-borderc-subtle bg-surface-2 text-ink-primary hover:border-borderc-strong hover:bg-surface-3/80'
        } ${buttonClassName}`}
      >
        <span className="flex min-w-0 items-center gap-1.5 truncate">
          {(selectedOption?.icon || icon) && (
            <span className={`shrink-0 ${isActiveVal ? 'text-brand' : 'text-ink-muted group-hover:text-ink-secondary'}`}>
              {selectedOption?.icon ?? icon}
            </span>
          )}
          <span className={`truncate ${mono ? 'font-mono' : ''}`}>
            {selectedOption ? selectedOption.label : placeholder}
          </span>
          {selectedOption?.badge && (
            <span className="shrink-0 rounded bg-surface-3 px-1 py-0.5 font-mono text-[9px] font-semibold text-ink-muted">
              {selectedOption.badge}
            </span>
          )}
        </span>

        <span className="flex shrink-0 items-center gap-0.5">
          {showClear && (
            <span
              role="button"
              tabIndex={-1}
              onClick={(e) => {
                e.stopPropagation();
                onChange(emptyValue);
                setOpen(false);
              }}
              className="rounded p-0.5 text-ink-muted hover:bg-surface-3 hover:text-ink-primary"
              aria-label="Clear"
            >
              <X className="h-3 w-3" />
            </span>
          )}
          <ChevronDown
            className={`h-3.5 w-3.5 text-ink-muted transition-transform duration-150 ${
              open ? 'rotate-180 text-brand' : ''
            }`}
          />
        </span>
      </button>

      {open &&
        createPortal(
          <div
            ref={menuRef}
            data-rl-portal="select-dropdown"
            dir={dir}
            role="listbox"
            style={menuStyle}
            className="rl-popover-in rounded-xl border border-borderc-strong bg-surface-1 shadow-elevated overflow-hidden"
          >
            {isSearchable && (
              <div className="border-b border-borderc-subtle bg-surface-2/60 p-1.5">
                <div className="relative flex items-center">
                  <Search className="pointer-events-none absolute start-2.5 h-3.5 w-3.5 text-ink-muted" />
                  <input
                    ref={searchInputRef}
                    type="text"
                    value={query}
                    onChange={(e) => setQuery(e.target.value)}
                    placeholder={searchPlaceholder || t('SearchOptions')}
                    className="h-7 w-full rounded-lg border border-borderc-subtle bg-surface-1 ps-8 pe-7 text-xs text-ink-primary placeholder:text-ink-muted focus:border-brand focus:outline-none"
                  />
                  {query && (
                    <button
                      type="button"
                      onClick={() => setQuery('')}
                      className="absolute end-2 text-ink-muted hover:text-ink-primary"
                    >
                      <X className="h-3 w-3" />
                    </button>
                  )}
                </div>
              </div>
            )}

            <div className="max-h-64 overflow-y-auto p-1 space-y-0.5">
              {filtered.length > 0 ? (
                filtered.map((opt, idx) => {
                  const isSelected = opt.value === value;
                  const isHighlighted = idx === highlightedIdx;
                  return (
                    <button
                      key={`${opt.value}-${idx}`}
                      type="button"
                      role="option"
                      aria-selected={isSelected}
                      disabled={opt.disabled}
                      onMouseEnter={() => setHighlightedIdx(idx)}
                      onClick={() => {
                        if (opt.disabled) return;
                        onChange(opt.value);
                        setOpen(false);
                        triggerRef.current?.focus();
                      }}
                      className={`flex w-full items-center justify-between gap-2 rounded-lg px-2.5 py-1.5 text-start text-xs transition-colors disabled:opacity-40 ${
                        isSelected
                          ? 'bg-brand-soft text-brand font-semibold'
                          : isHighlighted
                          ? 'bg-surface-2 text-ink-primary'
                          : 'text-ink-primary hover:bg-surface-2'
                      }`}
                    >
                      <span className="flex min-w-0 items-center gap-2">
                        {opt.icon && <span className="shrink-0 opacity-85">{opt.icon}</span>}
                        <span className="min-w-0">
                          <span className={`block truncate ${mono ? 'font-mono' : ''}`}>{opt.label}</span>
                          {opt.description && (
                            <span className="block truncate text-[10px] font-normal text-ink-muted">
                              {opt.description}
                            </span>
                          )}
                        </span>
                      </span>
                      <span className="flex shrink-0 items-center gap-1.5">
                        {opt.badge && (
                          <span className="rounded bg-surface-3 px-1.5 py-0.5 font-mono text-[9px] font-semibold text-ink-muted">
                            {opt.badge}
                          </span>
                        )}
                        {isSelected && <Check className="h-3.5 w-3.5 text-brand" />}
                      </span>
                    </button>
                  );
                })
              ) : (
                <div className="px-3 py-5 text-center text-xs text-ink-muted">{t('NoMatches')}</div>
              )}
            </div>
          </div>,
          document.body
        )}
    </div>
  );
};
