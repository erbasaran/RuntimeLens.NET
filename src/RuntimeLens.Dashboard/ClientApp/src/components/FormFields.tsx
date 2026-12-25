import React, { useState } from 'react';
import { AlertCircle, Eye, EyeOff, Shield } from 'lucide-react';
import type { DashboardUserRole } from '../types';
import { type Translate, usePrefs } from '../lib/i18n';
import { Badge, type BadgeTone } from './UiPrimitives';

export const Field: React.FC<{ label: string; hint?: string; className?: string; children: React.ReactNode }> = ({ label, hint, className = '', children }) => (
  <label className={`block min-w-0 space-y-1.5 ${className}`}>
    <span className="rl-label block">{label}</span>
    {children}
    {hint && <span className="block text-2xs leading-snug text-ink-muted">{hint}</span>}
  </label>
);

/** For groups of controls, where a click on the caption must not reach the first one. */
export const FieldGroup: React.FC<{ label: string; hint?: string; className?: string; children: React.ReactNode }> = ({ label, hint, className = '', children }) => (
  <div role="group" aria-label={label} className={`min-w-0 space-y-1.5 ${className}`}>
    <span className="rl-label block">{label}</span>
    {children}
    {hint && <p className="text-2xs leading-snug text-ink-muted">{hint}</p>}
  </div>
);

export const PasswordInput: React.FC<Omit<React.InputHTMLAttributes<HTMLInputElement>, 'type'> & { icon?: React.ReactNode }> = ({ icon, className = '', ...input }) => {
  const { t } = usePrefs();
  const [isVisible, setIsVisible] = useState(false);
  const label = t(isVisible ? 'HidePassword' : 'ShowPassword');
  return (
    <span className="relative flex items-center">
      {icon && <span className="pointer-events-none absolute start-3 text-ink-muted">{icon}</span>}
      <input {...input} type={isVisible ? 'text' : 'password'} className={`rl-input h-9 w-full pe-10 ${icon ? 'ps-9' : ''} ${className}`} />
      <button type="button" onClick={() => setIsVisible((v) => !v)} aria-label={label} title={label} className="absolute end-2 rounded-md p-1.5 text-ink-muted hover:bg-surface-3 hover:text-ink-primary">
        {isVisible ? <EyeOff className="h-3.5 w-3.5" /> : <Eye className="h-3.5 w-3.5" />}
      </button>
    </span>
  );
};

export const FormError: React.FC<{ message: string }> = ({ message }) =>
  message ? (
    <div role="alert" className="flex items-start gap-2.5 rounded-xl border border-crit/35 bg-crit/10 px-3.5 py-2.5 text-xs leading-relaxed text-crit-ink">
      <AlertCircle className="mt-0.5 h-4 w-4 shrink-0" aria-hidden />
      <span className="min-w-0 break-words">{message}</span>
    </div>
  ) : null;

export const getRoleLabel = (role: string, t: Translate): string => t(`Role${role}`, role);

const ROLE_TONES: Record<DashboardUserRole, BadgeTone> = { Admin: 'purple', Operator: 'info', Viewer: 'neutral' };

export const RoleBadge: React.FC<{ role: string; isRoot?: boolean }> = ({ role, isRoot }) => {
  const { t } = usePrefs();
  return (
    <Badge tone={ROLE_TONES[role as DashboardUserRole] ?? 'neutral'}>
      <Shield className="h-3 w-3" aria-hidden />
      {isRoot ? t('RootBadge') : getRoleLabel(role, t)}
    </Badge>
  );
};
