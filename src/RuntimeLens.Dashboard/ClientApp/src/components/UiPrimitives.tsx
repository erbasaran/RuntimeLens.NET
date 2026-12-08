import React, { useEffect } from 'react';
import { AlertCircle, Check, CheckCircle2, Info, Loader2, RefreshCw, Search, WifiOff, X } from 'lucide-react';
import { usePrefs } from '../lib/i18n';

export type BadgeTone = 'ok' | 'warn' | 'error' | 'info' | 'neutral' | 'purple' | 'cyan';

const TONE_CLASSES: Record<BadgeTone, string> = {
  ok: 'border-emerald-500/30 bg-emerald-500/12 text-emerald-700 dark:text-emerald-400',
  warn: 'border-amber-500/30 bg-amber-500/12 text-amber-700 dark:text-amber-400',
  error: 'border-rose-500/30 bg-rose-500/12 text-rose-700 dark:text-rose-400',
  info: 'border-blue-500/30 bg-blue-500/12 text-blue-700 dark:text-blue-400',
  purple: 'border-violet-500/30 bg-violet-500/12 text-violet-700 dark:text-violet-400',
  cyan: 'border-cyan-500/30 bg-cyan-500/12 text-cyan-700 dark:text-cyan-400',
  neutral: 'border-borderc-subtle bg-surface-2 text-ink-secondary',
};

export const Badge: React.FC<{ tone?: BadgeTone; children: React.ReactNode; className?: string }> = ({
  tone = 'neutral',
  children,
  className = '',
}) => (
  <span
    className={`inline-flex items-center gap-1 rounded-md border px-2 py-0.5 text-[11px] font-medium whitespace-nowrap ${TONE_CLASSES[tone]} ${className}`}
  >
    {children}
  </span>
);

export function severityTone(sev: string): BadgeTone {
  const s = (sev || '').toLowerCase();
  if (s === 'critical' || s === 'fatal' || s === 'error') return 'error';
  if (s === 'warning' || s === 'warn') return 'warn';
  if (s === 'information' || s === 'info') return 'info';
  if (s === 'debug') return 'purple';
  return 'neutral';
}

export function categoryTone(cat: string): BadgeTone {
  const c = (cat || '').toLowerCase();
  if (c === 'http' || c === 'httpclient') return 'info';
  if (c === 'sql' || c === 'database') return 'purple';
  if (c === 'redis' || c === 'cache') return 'error';
  if (c === 'method' || c === 'business') return 'cyan';
  return 'neutral';
}

interface KpiCardProps {
  label: string;
  value: string;
  sub?: string;
  icon: React.ReactNode;
  accent?: 'blue' | 'emerald' | 'amber' | 'rose' | 'violet' | 'cyan';
  onClick?: () => void;
}

const ACCENT_MAP = {
  blue: 'text-blue-600 dark:text-blue-400 bg-blue-500/12 border-blue-500/25',
  emerald: 'text-emerald-600 dark:text-emerald-400 bg-emerald-500/12 border-emerald-500/25',
  amber: 'text-amber-600 dark:text-amber-400 bg-amber-500/12 border-amber-500/25',
  rose: 'text-rose-600 dark:text-rose-400 bg-rose-500/12 border-rose-500/25',
  violet: 'text-violet-600 dark:text-violet-400 bg-violet-500/12 border-violet-500/25',
  cyan: 'text-cyan-600 dark:text-cyan-400 bg-cyan-500/12 border-cyan-500/25',
};

const BAR_MAP = {
  blue: 'bg-blue-500',
  emerald: 'bg-emerald-500',
  amber: 'bg-amber-500',
  rose: 'bg-rose-500',
  violet: 'bg-violet-500',
  cyan: 'bg-cyan-500',
};

export const KpiCard: React.FC<KpiCardProps> = ({
  label,
  value,
  sub,
  icon,
  accent = 'blue',
  onClick,
}) => (
  <div
    onClick={onClick}
    className={`rl-panel relative flex h-full min-h-[104px] flex-col justify-between overflow-hidden p-4 ${onClick ? 'cursor-pointer hover:border-borderc-strong' : ''
      }`}
  >
    <div className={`absolute top-0 start-0 end-0 h-[2px] ${BAR_MAP[accent]} opacity-70`} />
    <div className="flex items-start justify-between gap-2">
      <div className="min-w-0 flex-1">
        <div className="text-[11px] font-medium uppercase tracking-wider text-ink-muted truncate" title={label}>
          {label}
        </div>
        <div className="mt-1.5 text-2xl font-bold leading-tight tracking-tight text-ink-primary tabular-nums truncate" title={value}>
          {value}
        </div>
      </div>
      <div className={`flex h-9 w-9 shrink-0 items-center justify-center rounded-lg border ${ACCENT_MAP[accent]}`}>
        {icon}
      </div>
    </div>
    {sub ? (
      <div className="mt-2 text-[11px] leading-tight text-ink-secondary tabular-nums truncate" title={sub}>
        {sub}
      </div>
    ) : (
      <div className="mt-2 h-[14px]" />
    )}
  </div>
);

export const EmptyState: React.FC<{ icon: React.ReactNode; title: string; subtitle?: string }> = ({
  icon,
  title,
  subtitle,
}) => (
  <div className="flex flex-col items-center justify-center py-12 px-4 text-center">
    <div className="mb-3 flex h-11 w-11 items-center justify-center rounded-xl border border-borderc-subtle bg-surface-2 text-ink-muted">
      {icon}
    </div>
    <div className="text-sm font-medium text-ink-primary">{title}</div>
    {subtitle && <div className="mt-1 max-w-md text-xs text-ink-muted">{subtitle}</div>}
  </div>
);

export const ErrorState: React.FC<{
  error?: string | null;
  onRetry?: () => void;
  compact?: boolean;
}> = ({ error, onRetry, compact = false }) => {
  const { t } = usePrefs();
  const isNetwork =
    !error ||
    /network|fetch|failed to fetch|502|503|504|offline|unreachable/i.test(error);

  return (
    <div
      role="alert"
      className={`flex flex-col items-center justify-center text-center ${
        compact ? 'py-7 px-4' : 'py-14 px-6'
      }`}
    >
      <div className="mb-3 flex h-12 w-12 items-center justify-center rounded-2xl border border-rose-500/35 bg-rose-500/10 text-rose-600 dark:text-rose-400">
        {isNetwork ? <WifiOff className="h-5 w-5" /> : <AlertCircle className="h-5 w-5" />}
      </div>
      <div className="text-sm font-semibold text-ink-primary">
        {isNetwork ? t('ServerUnreachableTitle') : t('LoadErrorTitle')}
      </div>
      <div className="mt-1.5 max-w-md text-xs leading-relaxed text-ink-secondary">
        {t('ServerUnreachableDesc')}
      </div>
      {error && (
        <div className="mt-2.5 max-w-md truncate rounded-lg border border-rose-500/25 bg-rose-500/[0.06] px-2.5 py-1 font-mono text-[11px] text-rose-700 dark:text-rose-300">
          {error}
        </div>
      )}
      {onRetry && (
        <button
          type="button"
          onClick={onRetry}
          className="rl-btn-primary mt-4"
        >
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
    <div
      className={`flex items-center justify-center gap-2.5 text-xs text-ink-muted ${
        compact ? 'py-8' : 'py-14'
      }`}
    >
      <Loader2 className="h-4 w-4 animate-spin text-brand" />
      <span>{t('Loading')}</span>
    </div>
  );
};

export interface ToastItem {
  id: number;
  message: string;
  tone: 'ok' | 'error' | 'info';
}

export const ToastStack: React.FC<{ toasts: ToastItem[]; onDismiss: (id: number) => void }> = ({
  toasts,
  onDismiss,
}) => {
  if (toasts.length === 0) return null;
  return (
    <div className="fixed bottom-4 end-4 z-[80] flex flex-col gap-2 max-w-sm">
      {toasts.map((item) => (
        <div
          key={item.id}
          className="flex items-center gap-2.5 rounded-xl border border-borderc-strong bg-surface-1 px-3.5 py-2.5 text-xs font-medium text-ink-primary shadow-elevated"
        >
          {item.tone === 'ok' && <CheckCircle2 className="h-4 w-4 shrink-0 text-emerald-400" />}
          {item.tone === 'error' && <AlertCircle className="h-4 w-4 shrink-0 text-rose-400" />}
          {item.tone === 'info' && <Info className="h-4 w-4 shrink-0 text-blue-400" />}
          <span className="flex-1">{item.message}</span>
          <button
            type="button"
            onClick={() => onDismiss(item.id)}
            className="rounded p-0.5 text-ink-muted hover:text-ink-primary"
          >
            <X className="h-3.5 w-3.5" />
          </button>
        </div>
      ))}
    </div>
  );
};

export const Checkbox: React.FC<{
  checked: boolean;
  onChange: () => void;
  ariaLabel?: string;
}> = ({ checked, onChange, ariaLabel }) => (
  <button
    type="button"
    role="checkbox"
    aria-checked={checked}
    aria-label={ariaLabel}
    onClick={onChange}
    className={`inline-flex h-4 w-4 items-center justify-center rounded-[5px] border transition-all focus:outline-none focus:ring-2 focus:ring-brand/30 ${checked
        ? 'border-brand bg-brand text-white shadow-sm'
        : 'border-borderc-strong bg-surface-2 hover:border-brand/60'
      }`}
  >
    {checked && <Check className="h-3 w-3 stroke-[3]" />}
  </button>
);

export const SearchInput: React.FC<{
  value: string;
  onChange: (v: string) => void;
  placeholder: string;
  className?: string;
  size?: 'sm' | 'md';
}> = ({ value, onChange, placeholder, className = '', size = 'md' }) => (
  <div className={`relative flex items-center ${className}`}>
    <Search className="pointer-events-none absolute start-2.5 h-3.5 w-3.5 text-ink-muted" />
    <input
      type="text"
      value={value}
      onChange={(e) => onChange(e.target.value)}
      placeholder={placeholder}
      className={`rl-input w-full ps-8 pe-7 ${size === 'sm' ? 'h-7 text-[11px]' : 'h-8 text-xs'}`}
    />
    {value && (
      <button
        type="button"
        onClick={() => onChange('')}
        className="absolute end-2 rounded p-0.5 text-ink-muted hover:bg-surface-3 hover:text-ink-primary transition-colors"
        aria-label="Clear search"
      >
        <X className="h-3 w-3" />
      </button>
    )}
  </div>
);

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
  useEffect(() => {
    if (!open) return;
    const onEsc = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onCancel();
    };
    window.addEventListener('keydown', onEsc);
    return () => window.removeEventListener('keydown', onEsc);
  }, [open, onCancel]);

  if (!open) return null;
  return (
    <div className="fixed inset-0 z-[70] flex items-center justify-center p-4">
      <div className="fixed inset-0 bg-black/65 backdrop-blur-sm" onClick={onCancel} />
      <div className="rl-popover-in relative z-10 w-full max-w-md rounded-2xl border border-borderc-strong bg-surface-1 p-5 shadow-elevated">
        <h3 className="text-sm font-semibold text-ink-primary">{title}</h3>
        <p className="mt-2 text-xs leading-relaxed text-ink-secondary">{message}</p>
        <div className="mt-5 flex justify-end gap-2">
          <button type="button" className="rl-btn" onClick={onCancel}>
            {cancelLabel}
          </button>
          <button
            type="button"
            className={danger ? 'rl-btn-danger bg-rose-600 text-white border-rose-500 hover:bg-rose-500' : 'rl-btn-primary'}
            onClick={onConfirm}
          >
            {confirmLabel}
          </button>
        </div>
      </div>
    </div>
  );
};

const DRAWER_WIDTH_MAP = {
  sm: 'max-w-md',
  md: 'max-w-lg',
  lg: 'max-w-2xl',
  xl: 'max-w-3xl',
};

export const SlideOverDrawer: React.FC<{
  open: boolean;
  onClose: () => void;
  title: React.ReactNode;
  subtitle?: React.ReactNode;
  icon?: React.ReactNode;
  size?: 'sm' | 'md' | 'lg' | 'xl';
  footer?: React.ReactNode;
  closeDisabled?: boolean;
  zIndexClass?: string;
  children: React.ReactNode;
}> = ({
  open,
  onClose,
  title,
  subtitle,
  icon,
  size = 'md',
  footer,
  closeDisabled = false,
  zIndexClass = 'z-[75]',
  children,
}) => {
  const { t } = usePrefs();

  useEffect(() => {
    if (!open) return;
    const onEsc = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !closeDisabled) onClose();
    };
    window.addEventListener('keydown', onEsc);
    return () => window.removeEventListener('keydown', onEsc);
  }, [open, onClose, closeDisabled]);

  if (!open) return null;

  return (
    <div className={`fixed inset-0 ${zIndexClass} flex justify-end bg-black/60 backdrop-blur-sm`}>
      <div
        className="fixed inset-0"
        onClick={() => !closeDisabled && onClose()}
      />
      <div
        role="dialog"
        aria-modal="true"
        className={`rl-drawer-in relative z-10 flex h-full w-full ${DRAWER_WIDTH_MAP[size]} flex-col border-s border-borderc-strong bg-surface-1 shadow-elevated`}
      >
        <div className="flex shrink-0 items-start justify-between gap-3 border-b border-borderc-subtle px-5 py-4">
          <div className="flex items-start gap-2.5 min-w-0">
            {icon && (
              <div className="mt-0.5 flex h-8 w-8 shrink-0 items-center justify-center rounded-lg border border-brand/25 bg-brand-soft text-brand">
                {icon}
              </div>
            )}
            <div className="min-w-0">
              <h3 className="truncate text-sm font-semibold text-ink-primary">{title}</h3>
              {subtitle && (
                <p className="mt-0.5 text-[11px] leading-snug text-ink-muted">{subtitle}</p>
              )}
            </div>
          </div>
          <button
            type="button"
            disabled={closeDisabled}
            onClick={onClose}
            className="rounded-lg p-1.5 text-ink-muted hover:bg-surface-2 hover:text-ink-primary transition-colors disabled:opacity-50"
            aria-label={t('Close')}
          >
            <X className="h-4 w-4" />
          </button>
        </div>

        <div className="flex-1 overflow-y-auto px-5 py-4">{children}</div>

        {footer && (
          <div className="shrink-0 border-t border-borderc-subtle bg-surface-2/40 px-5 py-3">
            {footer}
          </div>
        )}
      </div>
    </div>
  );
};
