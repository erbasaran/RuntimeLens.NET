import React, { useRef, useState } from 'react';
import { Loader2, Lock, User } from 'lucide-react';
import { AltchaWidget, type AltchaWidgetHandle } from '../components/AltchaWidget';
import { FormError, PasswordInput } from '../components/FormFields';
import { LanguagePicker, ThemeButton } from '../components/TopBar';
import { ApiError, apiMutate } from '../lib/api';
import { getBootConfig } from '../lib/config';
import { usePrefs } from '../lib/i18n';

function getErrorKey(error: unknown): string {
  if (!(error instanceof ApiError)) return 'LoginErrorGeneric';
  if (error.kind === 'network' || error.kind === 'timeout') return 'ServerUnreachableDesc';
  if (error.kind === 'storage') return 'StorageUnavailableDesc';
  if (error.status === 429) return 'LoginErrorRateLimit';
  if (error.code === 'ALTCHA_INVALID') return 'LoginErrorAltcha';
  if (error.code === 'PASSWORD_NOT_CONFIGURED') return 'LoginErrorNotConfigured';
  return error.status === 401 ? 'LoginErrorCredentials' : 'LoginErrorGeneric';
}

export const LoginView: React.FC = () => {
  const { t } = usePrefs();
  const { iconUrl, altchaRequired } = getBootConfig();
  const challenge = useRef<AltchaWidgetHandle | null>(null);
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [error, setError] = useState('');

  const submit = async (event: React.FormEvent) => {
    event.preventDefault();
    if (isSubmitting) return;
    if (!username.trim() || !password) {
      setError('LoginErrorMissing');
      return;
    }
    setError('');
    setIsSubmitting(true);
    try {
      let altcha: string | null = null;
      if (altchaRequired !== false) {
        altcha = (await challenge.current?.verify()) ?? null;
        // The widget shows why the check failed.
        if (!altcha) {
          setIsSubmitting(false);
          return;
        }
      }
      await apiMutate('POST', '/api/auth/login', { username: username.trim(), password, altcha });
      window.location.reload();
    } catch (failure) {
      // A solution can be used only once.
      challenge.current?.reset();
      setError(getErrorKey(failure));
      setIsSubmitting(false);
    }
  };

  return (
    <div className="flex min-h-screen flex-col bg-surface-0 text-ink-primary">
      <header className="flex items-center justify-end gap-2 px-4 py-3">
        <LanguagePicker />
        <ThemeButton />
      </header>
      <main className="flex flex-1 items-center justify-center px-4 pb-16">
        <div className="w-full max-w-sm rounded-2xl border border-borderc-strong bg-surface-1 p-6 shadow-elevated sm:p-7">
          <div className="flex flex-col items-center text-center">
            <img src={iconUrl} alt="" className="h-12 w-12 object-contain" draggable={false} />
            <h1 className="mt-3 text-lg font-semibold tracking-tight">{t('LoginTitle')}</h1>
            <p className="mt-1 text-xs leading-relaxed text-ink-secondary">{t('LoginSubtitle')}</p>
          </div>

          <form onSubmit={(event) => void submit(event)} className="mt-6 space-y-4" noValidate>
            {error && <FormError message={t(error)} />}
            <label className="block space-y-1.5">
              <span className="rl-label">{t('Username')}</span>
              <span className="relative flex items-center">
                <User className="pointer-events-none absolute start-3 h-4 w-4 text-ink-muted" aria-hidden />
                <input type="text" autoComplete="username" autoCapitalize="none" spellCheck={false} autoFocus disabled={isSubmitting} value={username} onChange={(event) => setUsername(event.target.value)} className="rl-input h-10 w-full ps-9" />
              </span>
            </label>
            <label className="block space-y-1.5">
              <span className="rl-label">{t('Password')}</span>
              <PasswordInput autoComplete="current-password" disabled={isSubmitting} value={password} onChange={(event) => setPassword(event.target.value)} icon={<Lock className="h-4 w-4" />} className="h-10" />
            </label>
            {altchaRequired !== false && <AltchaWidget ref={challenge} disabled={isSubmitting} />}
            <button type="submit" disabled={isSubmitting} className="rl-btn-primary h-10 w-full text-sm">
              {isSubmitting && <Loader2 className="h-4 w-4 animate-spin" />}
              {t(isSubmitting ? 'SigningIn' : 'SignIn')}
            </button>
          </form>
        </div>
      </main>
    </div>
  );
};
