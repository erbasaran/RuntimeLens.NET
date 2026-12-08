import React, { useMemo, useRef, useState } from 'react';
import { AlertCircle, Eye, EyeOff, Globe, Loader2, Lock, Moon, Sun, User } from 'lucide-react';
import { apiUrl, getBootConfig } from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { AltchaWidget, type AltchaWidgetHandle } from '../components/AltchaWidget';
import { SelectDropdown } from '../components/SelectDropdown';

export const LoginView: React.FC = () => {
  const { t, lang, setLang, theme, toggleTheme, supportedLanguages } = usePrefs();
  const cfg = getBootConfig();
  const altchaRef = useRef<AltchaWidgetHandle | null>(null);

  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [showPassword, setShowPassword] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [errorMsg, setErrorMsg] = useState('');

  const altchaRequired = cfg.altchaRequired !== false;

  const langOptions = useMemo(
    () =>
      supportedLanguages.map((l) => ({
        value: l.code,
        label: l.nativeName,
        description: l.englishName !== l.nativeName ? l.englishName : undefined,
        badge: l.direction === 'rtl' ? `${l.code.toUpperCase()} · RTL` : l.code.toUpperCase(),
      })),
    [supportedLanguages]
  );

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (submitting) return;

    const cleanUser = username.trim();
    if (!cleanUser || !password) {
      setErrorMsg(t('LoginErrorCredentials'));
      return;
    }

    setErrorMsg('');
    setSubmitting(true);

    try {
      let altchaPayload: string | null = null;
      if (altchaRequired && altchaRef.current) {
        // Auto-verify smoothly on Sign In if the user hasn't clicked the verification card yet
        altchaPayload = await altchaRef.current.verify();
        if (!altchaPayload) {
          setSubmitting(false);
          return;
        }
      }

      const resp = await fetch(apiUrl('/api/auth/login'), {
        method: 'POST',
        credentials: 'same-origin',
        headers: {
          Accept: 'application/json',
          'Content-Type': 'application/json',
          'X-RuntimeLens-CSRF': '1',
        },
        body: JSON.stringify({
          username: cleanUser,
          password,
          altcha: altchaPayload,
        }),
      });

      if (!resp.ok) {
        // Challenges are strictly one-time use: reset immediately so retry solves a fresh challenge
        altchaRef.current?.reset();

        let code = '';
        try {
          const data = (await resp.json()) as { code?: string; error?: string };
          code = data?.code || '';
        } catch {
          // ignore
        }

        if (resp.status === 429 || code === 'RATE_LIMITED') {
          setErrorMsg(t('LoginErrorRateLimit'));
        } else if (code === 'ALTCHA_INVALID') {
          setErrorMsg(t('LoginErrorAltcha'));
        } else if (resp.status === 401 || code === 'INVALID_CREDENTIALS') {
          setErrorMsg(t('LoginErrorCredentials'));
        } else {
          setErrorMsg(t('LoginErrorGeneric'));
        }
        setSubmitting(false);
        return;
      }

      // Signed HttpOnly cookie is set: reload cleanly into the authenticated dashboard shell
      window.location.reload();
    } catch {
      altchaRef.current?.reset();
      setErrorMsg(t('LoginErrorGeneric'));
      setSubmitting(false);
    }
  };

  return (
    <div className="relative flex min-h-screen flex-col bg-surface-0 text-ink-primary overflow-hidden">
      {/* Subtle non-distracting atmospheric backdrop */}
      <div
        aria-hidden="true"
        className="pointer-events-none absolute inset-0 overflow-hidden"
      >
        <div className="absolute -top-32 left-1/2 h-[420px] w-[680px] -translate-x-1/2 rounded-full bg-brand/[0.08] blur-3xl" />
      </div>

      {/* Top utility controls: 5-Language switcher + Dark/Light theme */}
      <header className="relative z-10 flex items-center justify-end gap-2 px-5 py-4">
        <SelectDropdown
          size="md"
          align="end"
          searchable={false}
          value={lang}
          options={langOptions}
          onChange={setLang}
          icon={<Globe className="h-3.5 w-3.5 text-brand" />}
          ariaLabel="Language"
          minMenuWidth={205}
        />
        <button
          type="button"
          onClick={toggleTheme}
          title={theme === 'dark' ? t('ThemeLight') : t('ThemeDark')}
          className="rl-btn h-8 w-8 px-0"
          aria-label="Toggle theme"
        >
          {theme === 'dark' ? (
            <Sun className="h-3.5 w-3.5 text-amber-400" />
          ) : (
            <Moon className="h-3.5 w-3.5 text-indigo-600" />
          )}
        </button>
      </header>

      {/* Centered Login Card */}
      <main className="relative z-10 flex flex-1 items-center justify-center px-4 pb-12">
        <div className="w-full max-w-[412px] rounded-2xl border border-borderc-strong bg-surface-1 p-7 shadow-elevated">
          {/* Brand Header */}
          <div className="flex flex-col items-center text-center">
            <div className="flex h-14 w-14 items-center justify-center rounded-2xl border border-borderc-strong bg-surface-2 shadow-sm">
              <img
                src={cfg.iconUrl}
                alt="RuntimeLens"
                className="h-10 w-10 object-contain"
                draggable={false}
              />
            </div>
            <div className="mt-4 flex items-center gap-2">
              <h1 className="text-lg font-bold tracking-tight text-ink-primary">
                {t('LoginTitle')}
              </h1>
            </div>
            <p className="mt-1 text-xs leading-relaxed text-ink-secondary">
              {t('LoginSubtitle')}
            </p>
          </div>

          {/* Error Banner */}
          {errorMsg && (
            <div
              role="alert"
              className="mt-5 flex items-start gap-2.5 rounded-xl border border-rose-500/35 bg-rose-500/10 px-3.5 py-2.5 text-xs text-rose-700 dark:text-rose-300"
            >
              <AlertCircle className="mt-0.5 h-4 w-4 shrink-0 text-rose-500" />
              <span className="leading-relaxed">{errorMsg}</span>
            </div>
          )}

          {/* Sign-In Form */}
          <form onSubmit={handleSubmit} className="mt-6 space-y-4" noValidate>
            <div>
              <label
                htmlFor="rl-login-username"
                className="mb-1.5 block text-[11px] font-semibold uppercase tracking-wider text-ink-muted"
              >
                {t('Username')}
              </label>
              <div className="relative flex items-center">
                <User className="pointer-events-none absolute start-3 h-4 w-4 text-ink-muted" />
                <input
                  id="rl-login-username"
                  type="text"
                  autoComplete="username"
                  autoFocus
                  disabled={submitting}
                  value={username}
                  onChange={(e) => setUsername(e.target.value)}
                  placeholder={t('UsernamePlaceholder')}
                  className="rl-input h-10 w-full ps-9 pe-3 text-xs"
                />
              </div>
            </div>

            <div>
              <label
                htmlFor="rl-login-password"
                className="mb-1.5 block text-[11px] font-semibold uppercase tracking-wider text-ink-muted"
              >
                {t('Password')}
              </label>
              <div className="relative flex items-center">
                <Lock className="pointer-events-none absolute start-3 h-4 w-4 text-ink-muted" />
                <input
                  id="rl-login-password"
                  type={showPassword ? 'text' : 'password'}
                  autoComplete="current-password"
                  disabled={submitting}
                  value={password}
                  onChange={(e) => setPassword(e.target.value)}
                  placeholder={t('PasswordPlaceholder')}
                  className="rl-input h-10 w-full ps-9 pe-10 text-xs"
                />
                <button
                  type="button"
                  tabIndex={-1}
                  onClick={() => setShowPassword((prev) => !prev)}
                  aria-label={showPassword ? t('HidePassword') : t('ShowPassword')}
                  className="absolute end-2 rounded-md p-1.5 text-ink-muted hover:bg-surface-3 hover:text-ink-primary transition-colors"
                >
                  {showPassword ? <EyeOff className="h-3.5 w-3.5" /> : <Eye className="h-3.5 w-3.5" />}
                </button>
              </div>
            </div>

            {/* Unbranded clickable Proof-of-Work verification card */}
            {altchaRequired && (
              <div className="pt-0.5">
                <AltchaWidget ref={altchaRef} disabled={submitting} />
              </div>
            )}

            <button
              type="submit"
              disabled={submitting}
              className="rl-btn-primary mt-2 h-10 w-full text-xs font-semibold"
            >
              {submitting ? (
                <>
                  <Loader2 className="h-4 w-4 animate-spin" />
                  {t('SigningIn')}
                </>
              ) : (
                t('SignIn')
              )}
            </button>
          </form>
        </div>
      </main>
    </div>
  );
};
