import React, { forwardRef, useCallback, useImperativeHandle, useRef, useState } from 'react';
import { AlertCircle, Check, Loader2, Shield, ShieldCheck } from 'lucide-react';
import type { AltchaChallengeDto } from '../types';
import { apiUrl } from '../lib/api';
import { usePrefs } from '../lib/i18n';

export interface AltchaWidgetHandle {
  /** Ensures verification is completed; solves on-demand if idle/error, or returns existing token if already verified. */
  verify: () => Promise<string | null>;
  /** Clears current solution so the next attempt requests a fresh one-time challenge. */
  reset: () => void;
  /** Returns current verified payload token without triggering a new solve. */
  getPayload: () => string | null;
}

interface AltchaWidgetProps {
  disabled?: boolean;
  onStatusChange?: (status: VerificationState) => void;
}

export type VerificationState = 'idle' | 'verifying' | 'verified' | 'error' | 'rate_limited';

// Compact FIPS 180-4 SHA-256 fallback for plain HTTP internal LAN deployments where window.crypto.subtle is unavailable
const SHA256_K = new Uint32Array([
  0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
  0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
  0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
  0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
  0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
  0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
  0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
  0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
]);

const TEXT_ENCODER = new TextEncoder();

function sha256FallbackHex(input: string): string {
  const msg = TEXT_ENCODER.encode(input);
  const bitLen = msg.length * 8;
  const totalLen = Math.ceil((msg.length + 9) / 64) * 64;
  const padded = new Uint8Array(totalLen);
  padded.set(msg);
  padded[msg.length] = 0x80;
  const view = new DataView(padded.buffer);
  view.setUint32(totalLen - 8, Math.floor(bitLen / 0x100000000), false);
  view.setUint32(totalLen - 4, bitLen >>> 0, false);

  let h0 = 0x6a09e667;
  let h1 = 0xbb67ae85;
  let h2 = 0x3c6ef372;
  let h3 = 0xa54ff53a;
  let h4 = 0x510e527f;
  let h5 = 0x9b05688c;
  let h6 = 0x1f83d9ab;
  let h7 = 0x5be0cd19;

  const w = new Uint32Array(64);

  for (let offset = 0; offset < totalLen; offset += 64) {
    for (let i = 0; i < 16; i++) {
      w[i] = view.getUint32(offset + i * 4, false);
    }
    for (let i = 16; i < 64; i++) {
      const s0 = ((w[i - 15] >>> 7) | (w[i - 15] << 25)) ^ ((w[i - 15] >>> 18) | (w[i - 15] << 14)) ^ (w[i - 15] >>> 3);
      const s1 = ((w[i - 2] >>> 17) | (w[i - 2] << 15)) ^ ((w[i - 2] >>> 19) | (w[i - 2] << 13)) ^ (w[i - 2] >>> 10);
      w[i] = (w[i - 16] + s0 + w[i - 7] + s1) >>> 0;
    }

    let a = h0, b = h1, c = h2, d = h3, e = h4, f = h5, g = h6, h = h7;
    for (let i = 0; i < 64; i++) {
      const S1 = ((e >>> 6) | (e << 26)) ^ ((e >>> 11) | (e << 21)) ^ ((e >>> 25) | (e << 7));
      const ch = (e & f) ^ (~e & g);
      const temp1 = (h + S1 + ch + SHA256_K[i] + w[i]) >>> 0;
      const S0 = ((a >>> 2) | (a << 30)) ^ ((a >>> 13) | (a << 19)) ^ ((a >>> 22) | (a << 10));
      const maj = (a & b) ^ (a & c) ^ (b & c);
      const temp2 = (S0 + maj) >>> 0;

      h = g;
      g = f;
      f = e;
      e = (d + temp1) >>> 0;
      d = c;
      c = b;
      b = a;
      a = (temp1 + temp2) >>> 0;
    }

    h0 = (h0 + a) >>> 0;
    h1 = (h1 + b) >>> 0;
    h2 = (h2 + c) >>> 0;
    h3 = (h3 + d) >>> 0;
    h4 = (h4 + e) >>> 0;
    h5 = (h5 + f) >>> 0;
    h6 = (h6 + g) >>> 0;
    h7 = (h7 + h) >>> 0;
  }

  return [h0, h1, h2, h3, h4, h5, h6, h7]
    .map((v) => v.toString(16).padStart(8, '0'))
    .join('');
}

function bytesToHex(buf: ArrayBuffer): string {
  const arr = new Uint8Array(buf);
  let out = '';
  for (let i = 0; i < arr.length; i++) {
    out += arr[i].toString(16).padStart(2, '0');
  }
  return out;
}

async function solvePowChallenge(challenge: AltchaChallengeDto, isCancelled: () => boolean): Promise<number | null> {
  const target = challenge.challenge.toLowerCase();
  const max = Math.max(100, Math.min(1_000_000, challenge.maxnumber || 100_000));
  const subtle = typeof window !== 'undefined' && window.crypto?.subtle ? window.crypto.subtle : null;

  if (subtle) {
    const batchSize = 64;
    for (let start = 0; start <= max; start += batchSize) {
      if (isCancelled()) return null;
      const end = Math.min(max, start + batchSize - 1);
      const promises: Array<Promise<ArrayBuffer>> = [];
      for (let n = start; n <= end; n++) {
        promises.push(subtle.digest('SHA-256', TEXT_ENCODER.encode(`${challenge.salt}${n}`)));
      }
      const hashes = await Promise.all(promises);
      for (let i = 0; i < hashes.length; i++) {
        if (bytesToHex(hashes[i]) === target) {
          return start + i;
        }
      }
      if ((start & 1023) === 0) {
        await new Promise((r) => setTimeout(r, 0));
      }
    }
    return null;
  }

  // Fallback for non-HTTPS LAN environments
  for (let n = 0; n <= max; n++) {
    if ((n & 511) === 0) {
      if (isCancelled()) return null;
      await new Promise((r) => setTimeout(r, 0));
    }
    if (sha256FallbackHex(`${challenge.salt}${n}`) === target) {
      return n;
    }
  }
  return null;
}

/**
 * Unbranded, self-hosted Proof-of-Work security verification card.
 * Entire card surface is clickable and supports imperative auto-verification on Login submit.
 */
export const AltchaWidget = forwardRef<AltchaWidgetHandle, AltchaWidgetProps>(
  ({ disabled = false, onStatusChange }, ref) => {
    const { t } = usePrefs();
    const [status, setStatus] = useState<VerificationState>('idle');
    const payloadRef = useRef<string | null>(null);
    const inFlightRef = useRef<Promise<string | null> | null>(null);
    const runIdRef = useRef<number>(0);

    const updateStatus = useCallback(
      (next: VerificationState) => {
        setStatus(next);
        onStatusChange?.(next);
      },
      [onStatusChange]
    );

    const reset = useCallback(() => {
      runIdRef.current += 1;
      inFlightRef.current = null;
      payloadRef.current = null;
      updateStatus('idle');
    }, [updateStatus]);

    const verify = useCallback((): Promise<string | null> => {
      if (payloadRef.current) {
        return Promise.resolve(payloadRef.current);
      }
      if (inFlightRef.current) {
        return inFlightRef.current;
      }

      const currentRun = ++runIdRef.current;
      updateStatus('verifying');

      const task = (async (): Promise<string | null> => {
        try {
          const resp = await fetch(apiUrl('/api/auth/altcha'), {
            method: 'GET',
            credentials: 'same-origin',
            headers: { Accept: 'application/json' },
            cache: 'no-store',
          });

          if (runIdRef.current !== currentRun) return null;

          if (resp.status === 429) {
            updateStatus('rate_limited');
            return null;
          }

          if (!resp.ok) {
            updateStatus('error');
            return null;
          }

          const challenge = (await resp.json()) as AltchaChallengeDto;
          const solution = await solvePowChallenge(challenge, () => runIdRef.current !== currentRun);

          if (runIdRef.current !== currentRun) return null;

          if (solution === null) {
            updateStatus('error');
            return null;
          }

          const payloadJson = JSON.stringify({
            algorithm: challenge.algorithm,
            challenge: challenge.challenge,
            number: solution,
            salt: challenge.salt,
            signature: challenge.signature,
          });
          const encoded = btoa(payloadJson);
          payloadRef.current = encoded;
          updateStatus('verified');
          return encoded;
        } catch {
          if (runIdRef.current === currentRun) {
            updateStatus('error');
          }
          return null;
        } finally {
          if (runIdRef.current === currentRun) {
            inFlightRef.current = null;
          }
        }
      })();

      inFlightRef.current = task;
      return task;
    }, [updateStatus]);

    useImperativeHandle(
      ref,
      () => ({
        verify,
        reset,
        getPayload: () => payloadRef.current,
      }),
      [verify, reset]
    );

    const handleCardClick = () => {
      if (disabled || status === 'verifying' || status === 'verified') return;
      void verify();
    };

    const isClickable = !disabled && status !== 'verifying' && status !== 'verified';

    const cardClasses =
      status === 'verified'
        ? 'border-emerald-500/40 bg-emerald-500/[0.07]'
        : status === 'error' || status === 'rate_limited'
          ? 'border-rose-500/40 bg-rose-500/[0.06] hover:border-rose-500/60'
          : status === 'verifying'
            ? 'border-brand/50 bg-brand-soft/40'
            : 'border-borderc-strong bg-surface-2/80 hover:border-brand/60 hover:bg-surface-2';

    return (
      <button
        type="button"
        onClick={handleCardClick}
        disabled={disabled}
        aria-live="polite"
        aria-busy={status === 'verifying'}
        className={`group relative flex w-full items-center justify-between gap-3 overflow-hidden rounded-xl border px-3.5 py-3 text-start transition-all focus:outline-none focus:ring-2 focus:ring-brand/25 ${cardClasses} ${
          isClickable ? 'cursor-pointer active:scale-[0.995]' : 'cursor-default'
        }`}
      >
        <div className="flex min-w-0 items-center gap-3">
          {/* Interactive status checkbox indicator */}
          <div
            className={`flex h-6 w-6 shrink-0 items-center justify-center rounded-md border transition-all ${
              status === 'verified'
                ? 'border-emerald-500 bg-emerald-500 text-white shadow-sm'
                : status === 'verifying'
                  ? 'border-brand/50 bg-brand-soft text-brand'
                  : status === 'error' || status === 'rate_limited'
                    ? 'border-rose-500/60 bg-rose-500/10 text-rose-500'
                    : 'border-borderc-strong bg-surface-1 group-hover:border-brand'
            }`}
          >
            {status === 'verifying' && <Loader2 className="h-3.5 w-3.5 animate-spin" />}
            {status === 'verified' && <Check className="h-3.5 w-3.5 stroke-[3]" />}
            {(status === 'error' || status === 'rate_limited') && <AlertCircle className="h-3.5 w-3.5" />}
          </div>

          {/* Crisp unbranded status labels */}
          <div className="min-w-0">
            <div
              className={`truncate text-xs font-semibold ${
                status === 'verified'
                  ? 'text-emerald-700 dark:text-emerald-400'
                  : status === 'error' || status === 'rate_limited'
                    ? 'text-rose-700 dark:text-rose-400'
                    : 'text-ink-primary'
              }`}
            >
              {status === 'idle' && t('SecurityCheckIdle')}
              {status === 'verifying' && t('SecurityCheckVerifying')}
              {status === 'verified' && t('SecurityCheckVerified')}
              {status === 'error' && t('SecurityCheckError')}
              {status === 'rate_limited' && t('SecurityCheckRateLimited')}
            </div>
            {status === 'idle' && (
              <div className="mt-0.5 truncate text-[11px] text-ink-muted">
                {t('SecurityCheckSubIdle')}
              </div>
            )}
          </div>
        </div>

        {/* Pure shield icon — zero third-party branding */}
        <div className="shrink-0">
          {status === 'verified' ? (
            <ShieldCheck className="h-5 w-5 text-emerald-600 dark:text-emerald-400" />
          ) : (
            <Shield
              className={`h-5 w-5 transition-colors ${
                status === 'verifying'
                  ? 'text-brand animate-pulse'
                  : status === 'error' || status === 'rate_limited'
                    ? 'text-rose-500'
                    : 'text-ink-muted group-hover:text-brand'
              }`}
            />
          )}
        </div>

        {/* Subtle progress bar while solving PoW */}
        {status === 'verifying' && (
          <div className="absolute bottom-0 start-0 end-0 h-[2px] overflow-hidden bg-brand/15">
            <div className="h-full w-1/2 animate-pulse bg-brand" />
          </div>
        )}
      </button>
    );
  }
);

AltchaWidget.displayName = 'AltchaWidget';
