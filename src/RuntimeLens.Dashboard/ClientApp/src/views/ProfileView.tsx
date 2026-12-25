import React, { useState } from 'react';
import { Boxes, KeyRound, Pencil, SlidersHorizontal, User } from 'lucide-react';
import type { CurrentUserInfo } from '../types';
import { Field, FormError, PasswordInput, RoleBadge } from '../components/FormFields';
import { Badge, Fact, type Notify, Panel, SlideOverDrawer } from '../components/UiPrimitives';
import { ApiError, apiMutate, formatApiError } from '../lib/api';
import { formatUptime } from '../lib/format';
import { type Translate, usePrefs } from '../lib/i18n';

interface ProfileViewProps {
  currentUser: CurrentUserInfo;
  onUserUpdated: (user: CurrentUserInfo) => void;
  onNotify: Notify;
}

const FORM_ID = 'rl-profile-form';
const MIN_PASSWORD_LENGTH = 8;

function getInitials(name: string): string {
  const parts = name.trim().split(/\s+/);
  return (parts.length > 1 ? parts[0][0] + parts[parts.length - 1][0] : parts[0].slice(0, 2)).toUpperCase();
}

export const ProfileView: React.FC<ProfileViewProps> = ({ currentUser, onUserUpdated, onNotify }) => {
  const { t, lang, theme, autoRefreshMs, supportedLanguages } = usePrefs();
  const [dialog, setDialog] = useState<'name' | 'password' | null>(null);
  const name = currentUser.displayName || currentUser.username;
  const services = currentUser.allowedServices ?? [];

  const onSaved = (user: CurrentUserInfo | undefined, message: string) => {
    if (user) onUserUpdated(user);
    setDialog(null);
    onNotify(message, 'ok');
  };

  return (
    <div className="grid grid-cols-1 items-start gap-4 lg:grid-cols-2 lg:gap-5 2xl:grid-cols-[24rem_minmax(0,1fr)_minmax(0,1fr)]">
      <section className="rl-panel flex flex-wrap items-center justify-between gap-4 p-5 lg:max-2xl:col-span-2">
        <div className="flex min-w-0 items-center gap-4">
          <div className="flex h-14 w-14 shrink-0 items-center justify-center rounded-2xl border border-brand/30 bg-brand-soft text-lg font-semibold text-brand" aria-hidden>
            {getInitials(name)}
          </div>
          <div className="min-w-0">
            <div className="flex flex-wrap items-center gap-2">
              <h2 className="truncate text-base font-semibold">{name}</h2>
              <RoleBadge role={currentUser.role} isRoot={currentUser.isRoot} />
            </div>
            <div className="mt-0.5 font-mono text-xs text-ink-muted">@{currentUser.username}</div>
          </div>
        </div>
        <div className="flex flex-wrap gap-2">
          <button type="button" onClick={() => setDialog('name')} className="rl-btn">
            <Pencil className="h-3.5 w-3.5" />
            {t('EditProfile')}
          </button>
          <button type="button" onClick={() => setDialog('password')} className="rl-btn">
            <KeyRound className="h-3.5 w-3.5" />
            {t('ChangePasswordTitle')}
          </button>
        </div>
      </section>

        <Panel title={t('ServiceAccessScope')} icon={<Boxes className="h-4 w-4" />} bodyClassName="p-4">
          {currentUser.isRoot || currentUser.allServicesAccess !== false ? (
            <p className="text-xs text-ink-secondary">{t('AllServicesHint')}</p>
          ) : services.length > 0 ? (
            <div className="flex flex-wrap gap-1.5">
              {services.map((service) => (
                <Badge key={service} tone="info">
                  {service}
                </Badge>
              ))}
            </div>
          ) : (
            <p className="text-xs text-ink-muted">{t('NoServicesAssigned')}</p>
          )}
        </Panel>
        <Panel title={t('SavedWorkspacePrefs')} subtitle={t('SavedWorkspacePrefsDesc')} icon={<SlidersHorizontal className="h-4 w-4" />} bodyClassName="p-4">
          <dl className="grid grid-cols-2 gap-4 sm:grid-cols-3">
            {supportedLanguages.length > 1 && <Fact label={t('PrefLanguage')}>{supportedLanguages.find((l) => l.code === lang)?.nativeName ?? lang}</Fact>}
            <Fact label={t('PrefTheme')}>{t(theme === 'dark' ? 'ThemeDark' : 'ThemeLight')}</Fact>
            <Fact label={t('PrefAutoRefresh')}>{autoRefreshMs > 0 ? formatUptime(autoRefreshMs / 1000) : t('AutoOff')}</Fact>
          </dl>
        </Panel>

      {dialog === 'name' && <NameDrawer currentUser={currentUser} onClose={() => setDialog(null)} onSaved={(user) => onSaved(user, t('ProfileUpdatedSuccess'))} />}
      {dialog === 'password' && <PasswordDrawer username={currentUser.username} onClose={() => setDialog(null)} onSaved={(user) => onSaved(user, t('PasswordChangedSuccess'))} />}
    </div>
  );
};

interface DrawerProps {
  onClose: () => void;
  onSaved: (user: CurrentUserInfo | undefined) => void;
}

/** Sends a change of the own account and keeps the reason when it is refused. */
function useProfileUpdate(onSaved: DrawerProps['onSaved'], t: Translate) {
  const [isSaving, setIsSaving] = useState(false);
  const [error, setError] = useState('');
  const save = async (change: Record<string, string>) => {
    setError('');
    setIsSaving(true);
    try {
      onSaved((await apiMutate<{ user?: CurrentUserInfo }>('PUT', '/api/auth/profile', change)).user);
    } catch (failure) {
      setError(failure instanceof ApiError && failure.code === 'WRONG_PASSWORD' ? t('CurrentPasswordWrong') : formatApiError(failure, t('ProfileUpdateFailed')));
      setIsSaving(false);
    }
  };
  return { isSaving, error, setError, save };
}

const Footer: React.FC<{ isSaving: boolean; isDisabled: boolean; onClose: () => void }> = ({ isSaving, isDisabled, onClose }) => {
  const { t } = usePrefs();
  return (
    <div className="flex justify-end gap-2">
      <button type="button" className="rl-btn" disabled={isSaving} onClick={onClose}>
        {t('Cancel')}
      </button>
      <button type="submit" form={FORM_ID} className="rl-btn-primary" disabled={isSaving || isDisabled}>
        {t(isSaving ? 'Saving' : 'Save')}
      </button>
    </div>
  );
};

const NameDrawer: React.FC<DrawerProps & { currentUser: CurrentUserInfo }> = ({ currentUser, onClose, onSaved }) => {
  const { t } = usePrefs();
  const { isSaving, error, save } = useProfileUpdate(onSaved, t);
  const [displayName, setDisplayName] = useState(currentUser.displayName || currentUser.username);
  const name = displayName.trim();
  return (
    <SlideOverDrawer open size="sm" onClose={onClose} closeDisabled={isSaving} icon={<User className="h-4 w-4" />} title={t('EditProfile')} footer={<Footer isSaving={isSaving} isDisabled={!name || name === currentUser.displayName} onClose={onClose} />}>
      <form
        id={FORM_ID}
        className="space-y-4"
        onSubmit={(event) => {
          event.preventDefault();
          if (name) void save({ displayName: name });
        }}
      >
        <FormError message={error} />
        <Field label={t('DisplayName')}>
          <input type="text" autoFocus maxLength={80} value={displayName} onChange={(event) => setDisplayName(event.target.value)} className="rl-input h-9 w-full" />
        </Field>
      </form>
    </SlideOverDrawer>
  );
};

const PasswordDrawer: React.FC<DrawerProps & { username: string }> = ({ username, onClose, onSaved }) => {
  const { t } = usePrefs();
  const { isSaving, error, setError, save } = useProfileUpdate(onSaved, t);
  const [currentPassword, setCurrentPassword] = useState('');
  const [newPassword, setNewPassword] = useState('');
  const [confirmation, setConfirmation] = useState('');

  const submit = (event: React.FormEvent) => {
    event.preventDefault();
    if (newPassword.length < MIN_PASSWORD_LENGTH) setError(t('PasswordMinError'));
    else if (newPassword !== confirmation) setError(t('PasswordMismatchError'));
    else void save({ currentPassword, newPassword });
  };

  return (
    <SlideOverDrawer
      open
      size="sm"
      onClose={onClose}
      closeDisabled={isSaving}
      icon={<KeyRound className="h-4 w-4" />}
      title={t('ChangePasswordTitle')}
      subtitle={t('ChangePasswordSubtitle')}
      footer={<Footer isSaving={isSaving} isDisabled={!currentPassword || !newPassword || !confirmation} onClose={onClose} />}
    >
      <form id={FORM_ID} className="space-y-4" onSubmit={submit}>
        <FormError message={error} />
        {/* Password managers need the account the password belongs to. */}
        <input type="text" autoComplete="username" value={username} readOnly hidden />
        <Field label={t('CurrentPassword')}>
          <PasswordInput autoFocus autoComplete="current-password" value={currentPassword} onChange={(event) => setCurrentPassword(event.target.value)} />
        </Field>
        <Field label={t('NewPassword')} hint={t('PasswordHint')}>
          <PasswordInput autoComplete="new-password" maxLength={128} value={newPassword} onChange={(event) => setNewPassword(event.target.value)} />
        </Field>
        <Field label={t('ConfirmNewPassword')}>
          <PasswordInput autoComplete="new-password" maxLength={128} value={confirmation} onChange={(event) => setConfirmation(event.target.value)} />
        </Field>
      </form>
    </SlideOverDrawer>
  );
};
