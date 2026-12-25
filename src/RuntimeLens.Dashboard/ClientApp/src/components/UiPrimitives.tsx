import React, { useEffect, useId, useRef } from 'react';
import {
  AlertCircle,
  AlertTriangle,
  Check,
  CheckCircle2,
  ChevronLeft,
  ChevronRight,
  CircleDashed,
  DatabaseZap,
  Info,
  Loader2,
  RefreshCw,
  Search,
  ShieldX,
  TrendingDown,
  TrendingUp,
  WifiOff,
  X,
  XCircle,
} from 'lucide-react';
import type { HealthState } from '../types';
import { ApiError } from '../lib/api';
import { formatNumber, formatPercent, text } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { getCategoryIcon, getCategoryLabel, getCategorySlot, getHealthLabel, getSeverityLabel, normalizeSeverity } from '../lib/telemetry';
import { useChartPalette } from './EChart';
import { SelectDropdown } from './SelectDropdown';

export type BadgeTone = 'ok' | 'warn' | 'error' | 'info' | 'neutral' | 'purple' | 'cyan';

const TONE_CLASSES: Record<BadgeTone, string> = {
  ok: 'border-ok/30 bg-ok/10 text-ok-ink',
  warn: 'border-warn/35 bg-warn/12 text-warn-ink',
  error: 'border-crit/35 bg-crit/10 text-crit-ink',
  info: 'border-brand/30 bg-brand-soft text-brand',
  purple: 'border-violet-500/30 bg-violet-500/12 text-violet-700 dark:text-violet-300',
  cyan: 'border-cyan-500/30 bg-cyan-500/12 text-cyan-700 dark:text-cyan-300',
  neutral: 'border-borderc-subtle bg-surface-2 text-ink-secondary',
};

export const Badge: React.FC<{ tone?: BadgeTone; children: React.ReactNode; className?: string; title?: string }> = ({ tone = 'neutral', children, className = '', title }) => (
  <span
    title={title}
    className={`inline-flex max-w-full shrink-0 items-center gap-1 rounded-md border px-2 py-0.5 text-2xs font-medium whitespace-nowrap ${TONE_CLASSES[tone]} ${className}`}
  >
    {children}
  </span>
);

export function severityTone(severity: unknown): BadgeTone {
  switch (normalizeSeverity(severity)) {
    case 'Critical':
    case 'Error':
      return 'error';
    case 'Warning':
      return 'warn';
    case 'Information':
      return 'info';
    default:
      return 'neutral';
  }
}

export const SeverityBadge: React.FC<{ severity: unknown }> = ({ severity }) => {
  const { t } = usePrefs();
  const tone = severityTone(severity);
  const Icon = tone === 'error' ? XCircle : tone === 'warn' ? AlertTriangle : tone === 'info' ? Info : null;
  return (
    <Badge tone={tone}>
      {Icon && <Icon className="h-3 w-3" aria-hidden />}
      {getSeverityLabel(severity, t)}
    </Badge>
  );
};

export const CategoryBadge: React.FC<{ category: unknown }> = ({ category }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const Icon = getCategoryIcon(category);
  return (
    <Badge>
      <Icon className="h-3 w-3" style={{ color: palette.series[getCategorySlot(category)] }} aria-hidden />
      {getCategoryLabel(category, t)}
    </Badge>
  );
};

const HEALTH_STYLES: Record<HealthState, { icon: React.FC<{ className?: string }>; tone: BadgeTone; ink: string }> = {
  healthy: { icon: CheckCircle2, tone: 'ok', ink: 'text-ok-ink' },
  warning: { icon: AlertTriangle, tone: 'warn', ink: 'text-warn-ink' },
  critical: { icon: XCircle, tone: 'error', ink: 'text-crit-ink' },
  idle: { icon: CircleDashed, tone: 'neutral', ink: 'text-ink-muted' },
};

/** Status is always shown as symbol and color, never as color alone. */
export const HealthIcon: React.FC<{ state: HealthState; className?: string }> = ({ state, className = 'h-3.5 w-3.5' }) => {
  const { t } = usePrefs();
  const { icon: Icon, ink } = HEALTH_STYLES[state] ?? HEALTH_STYLES.idle;
  return (
    <span className={`inline-flex shrink-0 ${ink}`} title={getHealthLabel(state, t)}>
      <Icon className={className} />
      <span className="sr-only">{getHealthLabel(state, t)}</span>
    </span>
  );
};

export const HealthBadge: React.FC<{ state: HealthState }> = ({ state }) => {
  const { t } = usePrefs();
  const { icon: Icon, tone } = HEALTH_STYLES[state] ?? HEALTH_STYLES.idle;
  return (
    <Badge tone={tone}>
      <Icon className="h-3 w-3" />
      {getHealthLabel(state, t)}
    </Badge>
  );
};

export const ErrorRate: React.FC<{ percent: number; count?: number }> = ({ percent, count }) => {
  if (!percent) return <span className="text-ink-muted">{formatPercent(0)}</span>;
  return (
    <Badge tone={percent >= 5 ? 'error' : 'warn'}>
      {formatPercent(percent)}
      {count !== undefined && <span className="opacity-75">({formatNumber(count)})</span>}
    </Badge>
  );
};

/** Change against the previous period of the same length. */
export const Delta: React.FC<{ current: number; previous: number | null | undefined; lowerIsBetter?: boolean }> = ({ current, previous, lowerIsBetter }) => {
  const { t } = usePrefs();
  if (previous === null || previous === undefined || previous === 0) return null;
  const change = ((current - previous) / previous) * 100;
  const isFlat = Math.abs(change) < 1;
  const Icon = change > 0 ? TrendingUp : TrendingDown;
  const ink = isFlat || lowerIsBetter === undefined ? 'bg-surface-2 text-ink-secondary' : change > 0 === lowerIsBetter ? 'bg-crit/10 text-crit-ink' : 'bg-ok/10 text-ok-ink';
  return (
    <span className={`inline-flex items-center gap-1 rounded-md px-1.5 py-0.5 text-2xs font-medium whitespace-nowrap tabular-nums ${ink}`} title={t('VersusPrevious')}>
      {!isFlat && <Icon className="h-3 w-3" aria-hidden />}
      {isFlat ? `±${formatPercent(0)}` : `${change > 0 ? '+' : '−'}${formatPercent(Math.min(999, Math.abs(change)), 0)}`}
    </span>
  );
};

export const Sparkline: React.FC<{ values: number[]; color: string; height?: number; className?: string }> = ({ values, color, height = 34, className = '' }) => {
  const gradientId = useId();
  if (values.length < 2) return null;
  const width = 120;
  const peak = Math.max(...values, 1e-9);
  const points = values.map((value, index) => `${((index / (values.length - 1)) * width).toFixed(1)},${(height - 2 - (value / peak) * (height - 4)).toFixed(1)}`);
  return (
    <svg viewBox={`0 0 ${width} ${height}`} preserveAspectRatio="none" className={`block w-full ${className}`} style={{ height }} aria-hidden>
      <defs>
        <linearGradient id={gradientId} x1="0" y1="0" x2="0" y2="1">
          <stop offset="0" stopColor={color} stopOpacity="0.28" />
          <stop offset="1" stopColor={color} stopOpacity="0" />
        </linearGradient>
      </defs>
      <polygon points={`0,${height} ${points.join(' ')} ${width},${height}`} fill={`url(#${gradientId})`} />
      <polyline points={points.join(' ')} fill="none" stroke={color} strokeWidth="1.75" strokeLinejoin="round" strokeLinecap="round" vectorEffect="non-scaling-stroke" />
    </svg>
  );
};

interface KpiCardProps {
  label: string;
  value: string;
  sub?: React.ReactNode;
  icon: React.ReactNode;
  delta?: React.ReactNode;
  trend?: number[];
  tone?: 'default' | 'warn' | 'error';
  onClick?: () => void;
}

export const KpiCard: React.FC<KpiCardProps> = ({ label, value, sub, icon, delta, trend, tone = 'default', onClick }) => {
  const palette = useChartPalette();
  const color = tone === 'error' ? palette.crit : tone === 'warn' ? palette.warn : palette.series[0];
  const Element = onClick ? 'button' : 'div';
  return (
    <Element
      type={onClick ? 'button' : undefined}
      onClick={onClick}
      className={`rl-panel flex h-full flex-col overflow-hidden text-start ${onClick ? 'transition-colors hover:border-borderc-strong hover:bg-surface-2/40' : ''}`}
    >
      <div className="flex w-full flex-1 flex-col px-4 pt-3.5 pb-2.5">
        <div className="flex items-center gap-2.5 text-ink-secondary">
          <span className={`flex h-7 w-7 shrink-0 items-center justify-center rounded-lg ${tone === 'error' ? 'bg-crit/12 text-crit-ink' : tone === 'warn' ? 'bg-warn/14 text-warn-ink' : 'bg-brand-soft text-brand'}`}>{icon}</span>
          <span className="min-w-0 truncate text-xs font-medium" title={label}>
            {label}
          </span>
        </div>
        <div className="mt-2.5 flex flex-wrap items-center gap-x-2.5 gap-y-1">
          <span className="text-[1.75rem] leading-none font-semibold tracking-tight text-ink-primary tabular-nums">{value}</span>
          {delta}
        </div>
        {sub && <div className="mt-1.5 text-2xs leading-snug text-ink-muted">{sub}</div>}
      </div>
      {trend ? <Sparkline values={trend} color={color} /> : <div className="h-1.5" />}
    </Element>
  );
};

export const Panel: React.FC<{
  title: React.ReactNode;
  subtitle?: React.ReactNode;
  icon?: React.ReactNode;
  actions?: React.ReactNode;
  children: React.ReactNode;
  className?: string;
  bodyClassName?: string;
  isStale?: boolean;
  /** Without a line below the title, for content that has its own frame. */
  isPlain?: boolean;
}> = ({ title, subtitle, icon, actions, children, className = '', bodyClassName = '', isStale, isPlain }) => (
  <section className={`rl-panel flex flex-col overflow-hidden ${className}`}>
    <header className={`rl-panel-header flex-wrap ${isPlain ? 'min-h-0! border-b-0 pt-3.5 pb-1!' : ''}`}>
      <div className="flex min-w-0 items-center gap-2">
        {icon && <span className="shrink-0 text-ink-muted">{icon}</span>}
        <div className="min-w-0">
          <h2 className="truncate text-[0.8125rem] font-semibold text-ink-primary">{title}</h2>
          {subtitle && <p className="text-2xs leading-snug text-ink-muted">{subtitle}</p>}
        </div>
      </div>
      {actions && <div className="flex min-w-0 flex-wrap items-center gap-2">{actions}</div>}
    </header>
    <div className={`min-w-0 flex-1 transition-opacity ${isStale ? 'opacity-50' : ''} ${bodyClassName}`}>{children}</div>
  </section>
);

export interface TabItem<T extends string> {
  id: T;
  label: string;
  count?: number;
  icon?: React.ReactNode;
}

/** Compact switch between a few alternatives. */
export function Segmented<T extends string>({ items, value, onChange, label }: { items: TabItem<T>[]; value: T; onChange: (id: T) => void; label: string }) {
  return (
    <div role="group" aria-label={label} className="flex w-fit max-w-full overflow-x-auto rounded-lg border border-borderc-subtle bg-surface-2 p-0.5">
      {items.map((item) => (
        <button
          key={item.id}
          type="button"
          aria-pressed={item.id === value}
          onClick={() => onChange(item.id)}
          className={`inline-flex shrink-0 items-center gap-1.5 rounded-md px-2.5 py-1 text-2xs font-medium whitespace-nowrap transition-colors ${
            item.id === value ? 'bg-surface-1 text-ink-primary shadow-sm' : 'text-ink-muted hover:text-ink-primary'
          }`}
        >
          {item.icon}
          {item.label}
          {item.count !== undefined && <span className="tabular-nums opacity-70">{formatNumber(item.count)}</span>}
        </button>
      ))}
    </div>
  );
}

export function Tabs<T extends string>({ items, value, onChange }: { items: TabItem<T>[]; value: T; onChange: (id: T) => void }) {
  return (
    <div role="tablist" className="flex items-center gap-1 overflow-x-auto border-b border-borderc-subtle px-3">
      {items.map((item) => (
        <button
          key={item.id}
          type="button"
          role="tab"
          aria-selected={item.id === value}
          onClick={() => onChange(item.id)}
          className={`-mb-px inline-flex shrink-0 items-center gap-1.5 border-b-2 px-3 py-2.5 text-xs font-medium whitespace-nowrap transition-colors ${
            item.id === value ? 'border-brand text-brand' : 'border-transparent text-ink-secondary hover:text-ink-primary'
          }`}
        >
          {item.icon}
          {item.label}
          {item.count !== undefined && <span className="rounded-full bg-surface-2 px-1.5 text-[0.625rem] text-ink-muted tabular-nums">{formatNumber(item.count)}</span>}
        </button>
      ))}
    </div>
  );
}

export const FilterChip: React.FC<{ active: boolean; onClick: () => void; children: React.ReactNode }> = ({ active, onClick, children }) => (
  <button type="button" aria-pressed={active} onClick={onClick} className={`rl-chip h-6 whitespace-nowrap ${active ? 'rl-chip-active' : 'hover:border-borderc-strong hover:text-ink-primary'}`}>
    {children}
  </button>
);

export const RemovableChip: React.FC<{ label: string; value: string; onRemove: () => void }> = ({ label, value, onRemove }) => {
  const { t } = usePrefs();
  return (
    <span className="rl-chip rl-chip-active h-6 max-w-full pe-1">
      <span className="shrink-0 opacity-75">{label}:</span>
      <span className="truncate font-mono" title={value}>
        {value}
      </span>
      <button type="button" onClick={onRemove} className="shrink-0 rounded-full p-0.5 hover:bg-brand/20" aria-label={t('RemoveFilter')}>
        <X className="h-3 w-3" />
      </button>
    </span>
  );
};

export const EmptyState: React.FC<{ icon: React.ReactNode; title: string; subtitle?: string; action?: React.ReactNode }> = ({ icon, title, subtitle, action }) => (
  <div className="flex flex-col items-center justify-center px-4 py-12 text-center">
    <div className="mb-3 flex h-11 w-11 items-center justify-center rounded-xl border border-borderc-subtle bg-surface-2 text-ink-muted">{icon}</div>
    <div className="max-w-md text-sm font-medium text-ink-primary">{title}</div>
    {subtitle && <div className="mt-1 max-w-md text-xs leading-relaxed text-ink-muted">{subtitle}</div>}
    {action && <div className="mt-4">{action}</div>}
  </div>
);

function describeError(error: unknown, t: ReturnType<typeof usePrefs>['t']) {
  const kind = error instanceof ApiError ? error.kind : 'server';
  switch (kind) {
    case 'network':
    case 'timeout':
      return { Icon: WifiOff, title: t('ServerUnreachableTitle'), description: t(kind === 'timeout' ? 'ServerTimeoutDesc' : 'ServerUnreachableDesc'), detail: '' };
    case 'storage':
      return { Icon: DatabaseZap, title: t('StorageUnavailableTitle'), description: t('StorageUnavailableDesc'), detail: '' };
    case 'forbidden':
      return { Icon: ShieldX, title: t('ForbiddenTitle'), description: t('ForbiddenDesc'), detail: '' };
    default:
      return { Icon: AlertCircle, title: t('LoadErrorTitle'), description: t('LoadErrorDesc'), detail: error instanceof Error ? error.message : text(error) };
  }
}

export const ErrorState: React.FC<{ error?: unknown; onRetry?: () => void; compact?: boolean }> = ({ error, onRetry, compact = false }) => {
  const { t } = usePrefs();
  const { Icon, title, description, detail } = describeError(error, t);
  return (
    <div role="alert" className={`flex flex-col items-center justify-center px-6 text-center ${compact ? 'py-8' : 'py-14'}`}>
      <div className="mb-3 flex h-11 w-11 items-center justify-center rounded-xl border border-crit/35 bg-crit/10 text-crit-ink">
        <Icon className="h-5 w-5" />
      </div>
      <div className="text-sm font-semibold text-ink-primary">{title}</div>
      <div className="mt-1.5 max-w-md text-xs leading-relaxed text-ink-secondary">{description}</div>
      {detail && <div className="mt-2.5 max-w-full rounded-lg border border-borderc-subtle bg-surface-2 px-2.5 py-1 font-mono text-2xs break-words text-ink-secondary">{detail}</div>}
      {onRetry && (
        <button type="button" onClick={onRetry} className="rl-btn-primary mt-4">
          <RefreshCw className="h-3.5 w-3.5" />
          {t('Retry')}
        </button>
      )}
    </div>
  );
};

export const LoadingState: React.FC<{ compact?: boolean }> = ({ compact = false }) => {
  const { t } = usePrefs();
  return (
    <div role="status" className={`flex items-center justify-center gap-2.5 text-xs text-ink-muted ${compact ? 'py-8' : 'py-16'}`}>
      <Loader2 className="h-4 w-4 animate-spin text-brand" />
      <span>{t('Loading')}</span>
    </div>
  );
};

/** Outline of a page, so that the content does not push itself in when it arrives. Appears only when that takes a moment. */
const PageSkeleton: React.FC = () => {
  const { t } = usePrefs();
  return (
    <div role="status" className="rl-skeleton space-y-4 lg:space-y-5">
      <span className="sr-only">{t('Loading')}</span>
      <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:gap-4 xl:grid-cols-4" aria-hidden>
        {[0, 1, 2, 3].map((i) => (
          <div key={i} className="rl-panel h-34" />
        ))}
      </div>
      <div className="grid grid-cols-1 gap-4 lg:gap-5 xl:grid-cols-2" aria-hidden>
        <div className="rl-panel h-76" />
        <div className="rl-panel h-76" />
      </div>
      <div className="rl-panel h-96" aria-hidden />
    </div>
  );
};

/** Shows what a request has to offer: its data, the reason why there is none, or that it is still running. */
export function QueryView<T>({ query, children, compact }: { query: { data: T | null; error: unknown; reload: () => void }; children: (data: T) => React.ReactNode; compact?: boolean }) {
  if (query.data !== null) return <>{children(query.data)}</>;
  if (!query.error && !compact) return <PageSkeleton />;
  const content = query.error ? <ErrorState error={query.error} onRetry={query.reload} compact={compact} /> : <LoadingState compact />;
  return compact ? content : <div className="rl-panel">{content}</div>;
}

export const Pagination: React.FC<{
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
  isTotalCapped?: boolean;
  pageSizes?: number[];
  onChange: (page: number, pageSize: number) => void;
}> = ({ page, pageSize, totalCount, totalPages, isTotalCapped, pageSizes = [25, 50, 100], onChange }) => {
  const { t, dir } = usePrefs();
  if (totalCount === 0) return null;
  const Previous = dir === 'rtl' ? ChevronRight : ChevronLeft;
  const Next = dir === 'rtl' ? ChevronLeft : ChevronRight;
  const from = (page - 1) * pageSize + 1;
  return (
    <div className="flex flex-wrap items-center justify-between gap-2 border-t border-borderc-subtle px-4 py-2.5 text-xs text-ink-secondary">
      <span className="tabular-nums">
        {t('PageInfo', {
          from: formatNumber(from),
          to: formatNumber(Math.min(page * pageSize, Math.max(totalCount, from))),
          total: `${formatNumber(totalCount)}${isTotalCapped ? '+' : ''}`,
        })}
      </span>
      <div className="flex items-center gap-2">
        <SelectDropdown
          size="sm"
          align="end"
          searchable={false}
          value={String(pageSize)}
          onChange={(value) => onChange(1, Number(value))}
          options={pageSizes.map((size) => ({ value: String(size), label: t('PerPage', { count: size }) }))}
          ariaLabel={t('RowsPerPage')}
          minMenuWidth={120}
        />
        <button type="button" className="rl-btn h-7 w-7 px-0" disabled={page <= 1} onClick={() => onChange(page - 1, pageSize)} aria-label={t('Prev')} title={t('Prev')}>
          <Previous className="h-4 w-4" />
        </button>
        <button type="button" className="rl-btn h-7 w-7 px-0" disabled={page >= totalPages} onClick={() => onChange(page + 1, pageSize)} aria-label={t('Next')} title={t('Next')}>
          <Next className="h-4 w-4" />
        </button>
      </div>
    </div>
  );
};

export interface ToastItem {
  id: number;
  message: string;
  tone: 'ok' | 'error' | 'info';
}

export type Notify = (message: string, tone?: ToastItem['tone']) => void;

export const ToastStack: React.FC<{ toasts: ToastItem[]; onDismiss: (id: number) => void }> = ({ toasts, onDismiss }) => {
  const { t } = usePrefs();
  return (
    <div aria-live="polite" className="pointer-events-none fixed inset-x-0 top-16 z-[100] mx-auto flex w-fit max-w-[min(26rem,calc(100vw-2rem))] flex-col items-center gap-2">
      {toasts.map((toast) => (
        <div key={toast.id} className="rl-popover-in pointer-events-auto flex items-start gap-2.5 rounded-xl border border-borderc-strong bg-surface-1 px-3.5 py-2.5 text-xs font-medium text-ink-primary shadow-elevated">
          {toast.tone === 'ok' && <CheckCircle2 className="h-4 w-4 shrink-0 text-ok-ink" />}
          {toast.tone === 'error' && <AlertCircle className="h-4 w-4 shrink-0 text-crit-ink" />}
          {toast.tone === 'info' && <Info className="h-4 w-4 shrink-0 text-brand" />}
          <span className="min-w-0 flex-1 break-words">{toast.message}</span>
          <button type="button" onClick={() => onDismiss(toast.id)} className="rounded p-0.5 text-ink-muted hover:text-ink-primary" aria-label={t('Close')}>
            <X className="h-3.5 w-3.5" />
          </button>
        </div>
      ))}
    </div>
  );
};

export const Checkbox: React.FC<{ checked: boolean; onChange: () => void; ariaLabel?: string }> = ({ checked, onChange, ariaLabel }) => (
  <button
    type="button"
    role="checkbox"
    aria-checked={checked}
    aria-label={ariaLabel}
    onClick={onChange}
    className={`inline-flex h-4 w-4 shrink-0 items-center justify-center rounded-[5px] border transition-colors ${
      checked ? 'border-brand bg-brand text-white' : 'border-borderc-strong bg-surface-2 hover:border-brand/60'
    }`}
  >
    {checked && <Check className="h-3 w-3 stroke-[3]" />}
  </button>
);

export const SearchInput: React.FC<{ value: string; onChange: (value: string) => void; placeholder: string; className?: string; size?: 'sm' | 'md' }> = ({
  value,
  onChange,
  placeholder,
  className = '',
  size = 'md',
}) => {
  const { t } = usePrefs();
  return (
    <div className={`relative flex min-w-0 items-center ${className}`}>
      <Search className="pointer-events-none absolute start-2.5 h-3.5 w-3.5 text-ink-muted" aria-hidden />
      <input
        type="text"
        value={value}
        onChange={(event) => onChange(event.target.value)}
        placeholder={placeholder}
        aria-label={placeholder}
        spellCheck={false}
        className={`rl-input w-full ps-8 pe-8 ${size === 'sm' ? 'h-7 text-2xs' : 'h-8 text-xs'}`}
      />
      {value && (
        <button type="button" onClick={() => onChange('')} className="absolute end-2 rounded p-0.5 text-ink-muted hover:bg-surface-3 hover:text-ink-primary" aria-label={t('ClearSearch')}>
          <X className="h-3 w-3" />
        </button>
      )}
    </div>
  );
};

/** Keyboard behavior every dialog needs: Escape closes, focus moves in and back, and the page behind does not scroll. */
export function useDialog(open: boolean, onClose: () => void, closeDisabled = false) {
  const ref = useRef<HTMLDivElement | null>(null);
  const close = useRef(onClose);
  close.current = onClose;
  const disabled = useRef(closeDisabled);
  disabled.current = closeDisabled;

  useEffect(() => {
    if (!open) return;
    const previousFocus = document.activeElement as HTMLElement | null;
    const previousOverflow = document.body.style.overflow;
    document.body.style.overflow = 'hidden';
    if (!ref.current?.contains(document.activeElement)) ref.current?.focus();

    const onKeyDown = (event: KeyboardEvent) => {
      // Dialogs can open on top of each other; only the topmost one reacts.
      const dialogs = document.querySelectorAll('[data-rl-dialog]');
      if (dialogs[dialogs.length - 1] !== ref.current) return;
      if (event.key === 'Escape' && !event.defaultPrevented && !disabled.current) {
        close.current();
      } else if (event.key === 'Tab' && ref.current) {
        const items = Array.from(ref.current.querySelectorAll<HTMLElement>('button:not(:disabled), a[href], input:not(:disabled), select, textarea, [tabindex="0"]')).filter((e) => e.offsetParent !== null);
        if (items.length === 0) return;
        const [first, last] = [items[0], items[items.length - 1]];
        if (event.shiftKey && (document.activeElement === first || document.activeElement === ref.current)) {
          event.preventDefault();
          last.focus();
        } else if (!event.shiftKey && document.activeElement === last) {
          event.preventDefault();
          first.focus();
        }
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => {
      window.removeEventListener('keydown', onKeyDown);
      document.body.style.overflow = previousOverflow;
      previousFocus?.focus?.();
    };
  }, [open]);

  return { ref, tabIndex: -1, role: 'dialog', 'aria-modal': true, 'data-rl-dialog': '' } as const;
}

export const ConfirmModal: React.FC<{
  open: boolean;
  title: string;
  message: string;
  confirmLabel: string;
  cancelLabel: string;
  danger?: boolean;
  onConfirm: () => void;
  onCancel: () => void;
}> = ({ open, title, message, confirmLabel, cancelLabel, danger, onConfirm, onCancel }) => {
  const dialog = useDialog(open, onCancel);
  if (!open) return null;
  return (
    <div className="fixed inset-0 z-[80] flex items-center justify-center p-4">
      <div className="fixed inset-0 bg-black/60" onClick={onCancel} />
      <div {...dialog} aria-label={title} className="rl-popover-in relative z-10 w-full max-w-md rounded-2xl border border-borderc-strong bg-surface-1 p-5 shadow-elevated focus:outline-none">
        <h3 className="text-sm font-semibold text-ink-primary">{title}</h3>
        <p className="mt-2 text-xs leading-relaxed text-ink-secondary">{message}</p>
        <div className="mt-5 flex flex-wrap justify-end gap-2">
          <button type="button" className="rl-btn" onClick={onCancel}>
            {cancelLabel}
          </button>
          <button type="button" className={danger ? 'rl-btn-danger' : 'rl-btn-primary'} onClick={onConfirm}>
            {confirmLabel}
          </button>
        </div>
      </div>
    </div>
  );
};

const DRAWER_WIDTHS = { sm: 'max-w-md', md: 'max-w-lg', lg: 'max-w-2xl', xl: 'max-w-5xl' };

export const SlideOverDrawer: React.FC<{
  open: boolean;
  onClose: () => void;
  title: React.ReactNode;
  subtitle?: React.ReactNode;
  icon?: React.ReactNode;
  size?: keyof typeof DRAWER_WIDTHS;
  footer?: React.ReactNode;
  tabs?: React.ReactNode;
  closeDisabled?: boolean;
  zIndexClass?: string;
  bodyClassName?: string;
  children: React.ReactNode;
}> = ({ open, onClose, title, subtitle, icon, size = 'md', footer, tabs, closeDisabled = false, zIndexClass = 'z-[70]', bodyClassName = 'px-5 py-4', children }) => {
  const { t } = usePrefs();
  const dialog = useDialog(open, onClose, closeDisabled);
  if (!open) return null;

  return (
    <div className={`fixed inset-0 ${zIndexClass} flex justify-end bg-black/55`}>
      <div className="fixed inset-0" onClick={() => !closeDisabled && onClose()} />
      <div
        {...dialog}
        className={`rl-drawer-in relative z-10 flex h-full w-full ${DRAWER_WIDTHS[size]} flex-col border-s border-borderc-strong bg-surface-1 shadow-elevated focus:outline-none`}
      >
        <div className={`flex shrink-0 items-start justify-between gap-3 px-5 py-4 ${tabs ? 'pb-2' : 'border-b border-borderc-subtle'}`}>
          <div className="flex min-w-0 items-start gap-2.5">
            {icon && <div className="mt-0.5 flex h-8 w-8 shrink-0 items-center justify-center rounded-lg border border-brand/25 bg-brand-soft text-brand">{icon}</div>}
            <div className="min-w-0">
              <h3 className="text-sm font-semibold break-words text-ink-primary">{title}</h3>
              {subtitle && <div className="mt-1 text-2xs leading-snug text-ink-muted">{subtitle}</div>}
            </div>
          </div>
          <button type="button" disabled={closeDisabled} onClick={onClose} className="rounded-lg p-1.5 text-ink-muted transition-colors hover:bg-surface-2 hover:text-ink-primary disabled:opacity-50" aria-label={t('Close')}>
            <X className="h-4 w-4" />
          </button>
        </div>
        {tabs && <div className="shrink-0">{tabs}</div>}
        <div className={`min-w-0 flex-1 overflow-y-auto ${bodyClassName}`}>{children}</div>
        {footer && <div className="shrink-0 border-t border-borderc-subtle bg-surface-2/40 px-5 py-3">{footer}</div>}
      </div>
    </div>
  );
};

export const Fact: React.FC<{ label: string; children: React.ReactNode; mono?: boolean; className?: string }> = ({ label, children, mono, className = '' }) => (
  <div className={`min-w-0 ${className}`}>
    <dt className="rl-label">{label}</dt>
    <dd className={`mt-0.5 text-xs break-words text-ink-primary ${mono ? 'font-mono' : ''}`}>{children || '—'}</dd>
  </div>
);

export const MeterBar: React.FC<{ percent: number; color?: string; className?: string }> = ({ percent, color, className = '' }) => (
  <div className={`h-1.5 overflow-hidden rounded-full bg-surface-3 ${className}`}>
    <div className="h-full rounded-full bg-brand" style={{ width: `${Math.max(percent > 0 ? 2 : 0, Math.min(100, percent))}%`, backgroundColor: color }} />
  </div>
);
