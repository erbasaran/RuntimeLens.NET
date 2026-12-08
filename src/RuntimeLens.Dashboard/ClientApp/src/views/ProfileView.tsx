import React, { useMemo, useState } from 'react';
import {
  Boxes,
  CheckCircle2,
  Edit3,
  Eye,
  EyeOff,
  Globe,
  KeyRound,
  Moon,
  RefreshCw,
  Save,
  Shield,
  Sun,
  User,
} from 'lucide-react';
import type { CurrentUserInfo } from '../types';
import { apiMutate, formatApiError } from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { SlideOverDrawer } from '../components/UiPrimitives';

interface ProfileViewProps {
  currentUser: CurrentUserInfo;
  onUserUpdated: (updated: CurrentUserInfo) => void;
  onNotify: (msg: string, tone?: 'ok' | 'error' | 'info') => void;
}

function getInitials(name: string, username: string): string {
  const src = (name || username || '?').trim();
  const parts = src.split(/\s+/).filter(Boolean);
  if (parts.length >= 2) {
    return (parts[0][0] + parts[parts.length - 1][0]).toUpperCase();
  }
  return src.slice(0, 2).toUpperCase();
}

function formatRefreshLabel(ms: number, offLabel: string): string {
  if (!ms || ms <= 0) return offLabel;
  if (ms < 60_000) return `${Math.round(ms / 1000)}s`;
  if (ms % 3_600_000 === 0) return `${ms / 3_600_000}h`;
  return `${Math.round(ms / 60_000)}m`;
}

export const ProfileView: React.FC<ProfileViewProps> = ({
  currentUser,
  onUserUpdated,
  onNotify,
}) => {
  const { t, lang, theme, autoRefreshMs, isUserPrefsPersisted, supportedLanguages } = usePrefs();

  // Edit Profile right drawer state
  const [editDrawerOpen, setEditDrawerOpen] = useState(false);
  const [displayName, setDisplayName] = useState(currentUser.displayName || currentUser.username);
  const [editError, setEditError] = useState<string | null>(null);
  const [savingProfile, setSavingProfile] = useState(false);

  // Change Password right drawer state
  const [pwDrawerOpen, setPwDrawerOpen] = useState(false);
  const [currentPassword, setCurrentPassword] = useState('');
  const [newPassword, setNewPassword] = useState('');
  const [confirmPassword, setConfirmPassword] = useState('');
  const [showCurrentPw, setShowCurrentPw] = useState(false);
  const [showNewPw, setShowNewPw] = useState(false);
  const [showConfirmPw, setShowConfirmPw] = useState(false);
  const [savingPassword, setSavingPassword] = useState(false);
  const [pwError, setPwError] = useState<string | null>(null);

  const activeLangName = useMemo(() => {
    const info = supportedLanguages.find((l) => l.code.toLowerCase() === lang.toLowerCase());
    return info?.nativeName ?? lang.toUpperCase();
  }, [supportedLanguages, lang]);

  const roleBadgeStyle = currentUser.isRoot
    ? 'border-amber-500/35 bg-amber-500/12 text-amber-700 dark:text-amber-300'
    : currentUser.role === 'Admin'
      ? 'border-brand/35 bg-brand-soft text-brand'
      : currentUser.role === 'Operator'
        ? 'border-emerald-500/35 bg-emerald-500/12 text-emerald-700 dark:text-emerald-300'
        : 'border-borderc-strong bg-surface-2 text-ink-secondary';

  const openEditDrawer = () => {
    setDisplayName(currentUser.displayName || currentUser.username);
    setEditError(null);
    setEditDrawerOpen(true);
  };

  const openPasswordDrawer = () => {
    setCurrentPassword('');
    setNewPassword('');
    setConfirmPassword('');
    setShowCurrentPw(false);
    setShowNewPw(false);
    setShowConfirmPw(false);
    setPwError(null);
    setPwDrawerOpen(true);
  };

  const handleSaveDisplayName = async (e: React.FormEvent) => {
    e.preventDefault();
    setEditError(null);
    const trimmed = displayName.trim();
    if (!trimmed) {
      setEditError(t('ProfileDisplayNameRequired'));
      return;
    }
    setSavingProfile(true);
    try {
      const res = await apiMutate<{ updated: boolean; user: CurrentUserInfo }>('PUT', '/api/auth/profile', {
        displayName: trimmed,
      });
      if (res?.user) {
        onUserUpdated(res.user);
      }
      setEditDrawerOpen(false);
      onNotify(t('ProfileUpdatedSuccess'), 'ok');
    } catch (err) {
      const msg = formatApiError(err, t('ProfileUpdateFailed'));
      setEditError(msg);
      onNotify(msg, 'error');
    } finally {
      setSavingProfile(false);
    }
  };

  const handleChangePassword = async (e: React.FormEvent) => {
    e.preventDefault();
    setPwError(null);

    if (!currentPassword) {
      setPwError(t('CurrentPasswordRequired'));
      return;
    }
    if (newPassword.length < 8) {
      setPwError(t('PasswordHintMin8'));
      return;
    }
    if (newPassword !== confirmPassword) {
      setPwError(t('PasswordMismatchError'));
      return;
    }

    setSavingPassword(true);
    try {
      const res = await apiMutate<{ updated: boolean; user: CurrentUserInfo }>('PUT', '/api/auth/profile', {
        currentPassword,
        newPassword,
      });
      if (res?.user) {
        onUserUpdated(res.user);
      }
      setPwDrawerOpen(false);
      onNotify(t('PasswordChangedSuccess'), 'ok');
    } catch (err) {
      const msg = formatApiError(err, t('ProfileUpdateFailed'));
      setPwError(msg);
      onNotify(msg, 'error');
    } finally {
      setSavingPassword(false);
    }
  };

  const hasAllServices = currentUser.isRoot || currentUser.allServicesAccess !== false;
  const scopedServices = currentUser.allowedServices ?? [];
  const nameDirty = displayName.trim() !== (currentUser.displayName || currentUser.username).trim();

  return (
    <div className="space-y-4">
      {/* Clean Account Identity Banner with Action Buttons */}
      <div className="rl-panel p-5 flex flex-wrap items-center justify-between gap-4">
        <div className="flex items-center gap-4 min-w-0">
          <div className="flex h-14 w-14 shrink-0 items-center justify-center rounded-2xl border border-brand/30 bg-brand-soft text-lg font-bold text-brand shadow-sm">
            {getInitials(currentUser.displayName, currentUser.username)}
          </div>
          <div className="min-w-0 space-y-1">
            <div className="flex flex-wrap items-center gap-2">
              <h2 className="truncate text-base font-bold text-ink-primary">
                {currentUser.displayName || currentUser.username}
              </h2>
              <span
                className={`inline-flex items-center gap-1 rounded-full border px-2 py-0.5 text-[10px] font-bold uppercase tracking-wider ${roleBadgeStyle}`}
              >
                <Shield className="h-2.5 w-2.5" />
                {currentUser.isRoot ? t('RootBadge') : currentUser.role}
              </span>
            </div>
            <div className="flex flex-wrap items-center gap-2 text-xs text-ink-muted">
              <span className="font-mono">@{currentUser.username}</span>
              <span>·</span>
              <span>{t('ProfileSubtitle')}</span>
            </div>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <button
            type="button"
            onClick={openEditDrawer}
            className="rl-btn h-8 px-3 text-xs"
          >
            <Edit3 className="h-3.5 w-3.5" />
            {t('ProfileDetailsTitle')}
          </button>
          <button
            type="button"
            onClick={openPasswordDrawer}
            className="rl-btn-primary h-8 px-3 text-xs"
          >
            <KeyRound className="h-3.5 w-3.5" />
            {t('ChangePasswordTitle')}
          </button>
        </div>
      </div>

      {/* Balanced 2-Column Account Details */}
      <div className="grid grid-cols-1 gap-4 lg:grid-cols-2">
        {/* Service Access Scope Card */}
        <div className="rl-panel p-5 space-y-3">
          <div className="flex items-center justify-between gap-2">
            <div className="flex items-center gap-2">
              <div className="flex h-8 w-8 items-center justify-center rounded-lg border border-brand/25 bg-brand-soft text-brand">
                <Boxes className="h-4 w-4" />
              </div>
              <div>
                <div className="text-xs font-semibold text-ink-primary">{t('ServiceAccessScope')}</div>
                <div className="text-[11px] text-ink-muted">
                  {hasAllServices ? t('AllServicesAccessLabel') : t('SelectedServicesOnly')}
                </div>
              </div>
            </div>
            {hasAllServices && (
              <span className="inline-flex items-center gap-1 rounded-full border border-emerald-500/30 bg-emerald-500/10 px-2.5 py-0.5 text-[10px] font-semibold text-emerald-700 dark:text-emerald-300">
                <CheckCircle2 className="h-3 w-3" />
                {t('AllServicesAccessLabel')}
              </span>
            )}
          </div>

          <div className="pt-1">
            {hasAllServices ? (
              <p className="text-xs leading-relaxed text-ink-secondary">
                {t('AllServicesAccessLabel')} — {t('PermittedServicesLabel')}
              </p>
            ) : scopedServices.length > 0 ? (
              <div className="flex flex-wrap gap-1.5">
                {scopedServices.map((svc) => (
                  <span
                    key={svc}
                    className="inline-flex items-center rounded-lg border border-brand/30 bg-brand-soft px-2.5 py-1 font-mono text-[11px] font-medium text-brand"
                  >
                    {svc}
                  </span>
                ))}
              </div>
            ) : (
              <div className="text-xs text-ink-muted">{t('NoServicesAssigned')}</div>
            )}
          </div>
        </div>

        {/* Saved Workspace Preferences Card */}
        <div className="rl-panel p-5 space-y-3">
          <div className="flex items-center justify-between gap-2">
            <div className="text-xs font-semibold text-ink-primary">{t('SavedWorkspacePrefs')}</div>
            {isUserPrefsPersisted && (
              <span className="inline-flex items-center gap-1 rounded-full border border-emerald-500/30 bg-emerald-500/10 px-2.5 py-0.5 text-[10px] font-semibold text-emerald-700 dark:text-emerald-300">
                <CheckCircle2 className="h-3 w-3" />
                {t('SyncedLocally')}
              </span>
            )}
          </div>
          <p className="text-[11px] leading-relaxed text-ink-muted">
            {t('SavedWorkspacePrefsDesc')}
          </p>
          <div className="grid grid-cols-3 gap-2.5 pt-1">
            <div className="rounded-xl border border-borderc-subtle bg-surface-2/70 p-3">
              <div className="flex items-center gap-1 text-[10px] font-semibold uppercase tracking-wider text-ink-muted">
                <Globe className="h-3 w-3 text-brand" />
                {t('PrefLanguage')}
              </div>
              <div className="mt-1 truncate text-xs font-semibold text-ink-primary">
                {activeLangName}
              </div>
            </div>
            <div className="rounded-xl border border-borderc-subtle bg-surface-2/70 p-3">
              <div className="flex items-center gap-1 text-[10px] font-semibold uppercase tracking-wider text-ink-muted">
                {theme === 'dark' ? (
                  <Moon className="h-3 w-3 text-indigo-400" />
                ) : (
                  <Sun className="h-3 w-3 text-amber-500" />
                )}
                {t('PrefTheme')}
              </div>
              <div className="mt-1 truncate text-xs font-semibold text-ink-primary">
                {theme === 'dark' ? t('ThemeDark') : t('ThemeLight')}
              </div>
            </div>
            <div className="rounded-xl border border-borderc-subtle bg-surface-2/70 p-3">
              <div className="flex items-center gap-1 text-[10px] font-semibold uppercase tracking-wider text-ink-muted">
                <RefreshCw className="h-3 w-3 text-emerald-500" />
                {t('PrefAutoRefresh')}
              </div>
              <div className="mt-1 truncate font-mono text-xs font-semibold text-ink-primary">
                {formatRefreshLabel(autoRefreshMs, t('AutoOff'))}
              </div>
            </div>
          </div>
        </div>
      </div>

      {/* RIGHT SLIDE-OVER DRAWER: EDIT PROFILE DETAILS */}
      <SlideOverDrawer
        open={editDrawerOpen}
        onClose={() => setEditDrawerOpen(false)}
        closeDisabled={savingProfile}
        size="sm"
        icon={<User className="h-4 w-4" />}
        title={t('ProfileDetailsTitle')}
        subtitle={t('ProfileDetailsSubtitle')}
        footer={
          <div className="flex justify-end gap-2">
            <button
              type="button"
              className="rl-btn h-8 px-3 text-xs"
              disabled={savingProfile}
              onClick={() => setEditDrawerOpen(false)}
            >
              {t('Cancel')}
            </button>
            <button
              type="submit"
              form="rl-edit-profile-form"
              disabled={savingProfile || !nameDirty}
              className="rl-btn-primary h-8 px-4 text-xs disabled:opacity-50"
            >
              <Save className="h-3.5 w-3.5" />
              {savingProfile ? t('Saving') : t('SaveProfileBtn')}
            </button>
          </div>
        }
      >
        <form id="rl-edit-profile-form" onSubmit={handleSaveDisplayName} className="space-y-4 text-xs">
          {editError && (
            <div className="rounded-lg border border-rose-500/35 bg-rose-500/10 px-3 py-2 text-xs text-rose-700 dark:text-rose-300">
              {editError}
            </div>
          )}

          <div className="space-y-1.5">
            <label className="block text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('Username')}
            </label>
            <input
              type="text"
              value={currentUser.username}
              disabled
              className="rl-input h-9 w-full font-mono text-xs opacity-65 cursor-not-allowed"
            />
          </div>

          <div className="space-y-1.5">
            <label className="block text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('DisplayName')}
            </label>
            <input
              type="text"
              value={displayName}
              onChange={(e) => setDisplayName(e.target.value)}
              maxLength={80}
              placeholder={t('DisplayNamePlaceholder')}
              className="rl-input h-9 w-full text-xs"
              autoFocus
              required
            />
          </div>
        </form>
      </SlideOverDrawer>

      {/* RIGHT SLIDE-OVER DRAWER: CHANGE PASSWORD */}
      <SlideOverDrawer
        open={pwDrawerOpen}
        onClose={() => setPwDrawerOpen(false)}
        closeDisabled={savingPassword}
        size="sm"
        icon={<KeyRound className="h-4 w-4" />}
        title={t('ChangePasswordTitle')}
        subtitle={t('ChangePasswordSubtitle')}
        footer={
          <div className="flex justify-end gap-2">
            <button
              type="button"
              className="rl-btn h-8 px-3 text-xs"
              disabled={savingPassword}
              onClick={() => setPwDrawerOpen(false)}
            >
              {t('Cancel')}
            </button>
            <button
              type="submit"
              form="rl-change-password-form"
              disabled={savingPassword || !currentPassword || !newPassword || !confirmPassword}
              className="rl-btn-primary h-8 px-4 text-xs disabled:opacity-50"
            >
              <KeyRound className="h-3.5 w-3.5" />
              {savingPassword ? t('Saving') : t('UpdatePasswordBtn')}
            </button>
          </div>
        }
      >
        <form id="rl-change-password-form" onSubmit={handleChangePassword} className="space-y-4 text-xs">
          {pwError && (
            <div className="rounded-lg border border-rose-500/35 bg-rose-500/10 px-3 py-2 text-xs text-rose-700 dark:text-rose-300">
              {pwError}
            </div>
          )}

          <div className="space-y-1.5">
            <label className="block text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('CurrentPassword')}
            </label>
            <div className="relative">
              <input
                type={showCurrentPw ? 'text' : 'password'}
                value={currentPassword}
                onChange={(e) => setCurrentPassword(e.target.value)}
                autoComplete="current-password"
                className="rl-input h-9 w-full pe-9 text-xs"
                autoFocus
                required
              />
              <button
                type="button"
                onClick={() => setShowCurrentPw((v) => !v)}
                className="absolute inset-y-0 end-0 flex items-center px-2.5 text-ink-muted hover:text-ink-primary"
                tabIndex={-1}
              >
                {showCurrentPw ? <EyeOff className="h-3.5 w-3.5" /> : <Eye className="h-3.5 w-3.5" />}
              </button>
            </div>
          </div>

          <div className="space-y-1.5">
            <label className="block text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('NewPassword')}
            </label>
            <div className="relative">
              <input
                type={showNewPw ? 'text' : 'password'}
                value={newPassword}
                onChange={(e) => setNewPassword(e.target.value)}
                autoComplete="new-password"
                minLength={8}
                maxLength={128}
                placeholder={t('PasswordHintMin8')}
                className="rl-input h-9 w-full pe-9 text-xs"
                required
              />
              <button
                type="button"
                onClick={() => setShowNewPw((v) => !v)}
                className="absolute inset-y-0 end-0 flex items-center px-2.5 text-ink-muted hover:text-ink-primary"
                tabIndex={-1}
              >
                {showNewPw ? <EyeOff className="h-3.5 w-3.5" /> : <Eye className="h-3.5 w-3.5" />}
              </button>
            </div>
          </div>

          <div className="space-y-1.5">
            <label className="block text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
              {t('ConfirmNewPassword')}
            </label>
            <div className="relative">
              <input
                type={showConfirmPw ? 'text' : 'password'}
                value={confirmPassword}
                onChange={(e) => setConfirmPassword(e.target.value)}
                autoComplete="new-password"
                minLength={8}
                maxLength={128}
                className="rl-input h-9 w-full pe-9 text-xs"
                required
              />
              <button
                type="button"
                onClick={() => setShowConfirmPw((v) => !v)}
                className="absolute inset-y-0 end-0 flex items-center px-2.5 text-ink-muted hover:text-ink-primary"
                tabIndex={-1}
              >
                {showConfirmPw ? <EyeOff className="h-3.5 w-3.5" /> : <Eye className="h-3.5 w-3.5" />}
              </button>
            </div>
          </div>
        </form>
      </SlideOverDrawer>
    </div>
  );
};
