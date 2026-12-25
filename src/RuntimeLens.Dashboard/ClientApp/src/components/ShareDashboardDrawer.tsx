import React, { useEffect, useState } from 'react';
import { Copy, ExternalLink, Globe, Link2, RefreshCw, ShieldCheck, TriangleAlert } from 'lucide-react';
import type { DashboardDefinition, DashboardShareResponse } from '../types';
import { apiMutate, copyToClipboard, formatApiError } from '../lib/api';
import { getBootConfig } from '../lib/config';
import { formatNumber, formatTimestamp } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { getTitle, WIDGET_SOURCES } from '../lib/widgets';
import { SelectDropdown } from './SelectDropdown';
import { Checkbox, type Notify, SlideOverDrawer } from './UiPrimitives';

const KEEP = 'keep';

export const ShareDashboardDrawer: React.FC<{ dashboard: DashboardDefinition; onClose: () => void; onShared: (share: Partial<DashboardDefinition>) => void; notify: Notify }> = ({ dashboard, onClose, onShared, notify }) => {
  const { t } = usePrefs();
  const hasExpiry = Boolean(dashboard.isPublic && dashboard.publicExpiresAtUtc);
  const [expiry, setExpiry] = useState(hasExpiry ? KEEP : '0');
  const [maxRange, setMaxRange] = useState(dashboard.publicMaxTimeRange || '24h');
  const [allowsRange, setAllowsRange] = useState(dashboard.publicAllowTimeRangeSelection !== false);
  const [isBusy, setIsBusy] = useState(false);
  useEffect(() => setExpiry(hasExpiry ? KEEP : '0'), [hasExpiry]);

  const url = dashboard.isPublic && dashboard.publicToken ? `${window.location.origin}${getBootConfig().routePrefix.replace(/\/$/, '')}/public/${dashboard.publicToken}` : '';
  const hiddenCount = dashboard.widgets.filter((w) => WIDGET_SOURCES[w.dataSource]?.isSensitive).length;

  const share = async (enabled: boolean, rotateToken = false) => {
    setIsBusy(true);
    try {
      const { isPublic, publicToken, publicExpiresAtUtc, publicMaxTimeRange, publicAllowTimeRangeSelection } = await apiMutate<DashboardShareResponse>('POST', `/api/dashboards/${encodeURIComponent(dashboard.id)}/share`, {
        enabled,
        expiresInHours: expiry === KEEP ? null : Number(expiry),
        maxTimeRange: maxRange,
        allowTimeRangeSelection: allowsRange,
        rotateToken,
      });
      onShared({ isPublic, publicToken, publicExpiresAtUtc, publicMaxTimeRange, publicAllowTimeRangeSelection });
      notify(t('SavedMsg'), 'ok');
    } catch (error) {
      notify(formatApiError(error, t('RequestFailed')), 'error');
    } finally {
      setIsBusy(false);
    }
  };

  return (
    <SlideOverDrawer
      open
      onClose={onClose}
      closeDisabled={isBusy}
      icon={<ShieldCheck className="h-4 w-4" />}
      title={`${t('PublicDashboard')} · ${getTitle(dashboard.name, t)}`}
      subtitle={t('PublicShareDesc')}
      footer={
        <div className="flex flex-wrap justify-end gap-2">
          {dashboard.isPublic && (
            <button type="button" disabled={isBusy} className="rl-btn-danger me-auto" onClick={() => void share(false)}>
              {t('RevokePublic')}
            </button>
          )}
          <button type="button" className="rl-btn" disabled={isBusy} onClick={onClose}>
            {t('Close')}
          </button>
          <button type="button" disabled={isBusy} className="rl-btn-primary" onClick={() => void share(true)}>
            <Globe className="h-3.5 w-3.5" />
            {t(dashboard.isPublic ? 'Save' : 'EnablePublicSharing')}
          </button>
        </div>
      }
    >
      <div className="space-y-4 text-xs">
        {hiddenCount > 0 && (
          <div className="flex items-start gap-2.5 rounded-xl border border-warn/40 bg-warn/10 p-3 leading-relaxed text-warn-ink">
            <TriangleAlert className="mt-0.5 h-4 w-4 shrink-0" />
            <span>{t('SensitiveWidgetsHidden', { count: formatNumber(hiddenCount) })}</span>
          </div>
        )}

        {url && (
          <div className="space-y-2.5 rounded-xl border border-ok/35 bg-ok/5 p-3.5">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <span className="inline-flex items-center gap-1.5 text-2xs font-semibold text-ok-ink">
                <Link2 className="h-3.5 w-3.5" />
                {t('PublicLinkLabel')}
              </span>
              <span className="text-2xs text-ink-muted">{dashboard.publicExpiresAtUtc ? t('ExpiresAt', { time: formatTimestamp(dashboard.publicExpiresAtUtc, false) }) : t('ExpireNever')}</span>
            </div>
            <input type="text" readOnly value={url} aria-label={t('PublicLinkLabel')} dir="ltr" className="rl-input w-full font-mono text-2xs" onFocus={(event) => event.currentTarget.select()} />
            <div className="flex flex-wrap items-center gap-2">
              <button
                type="button"
                className="rl-btn"
                onClick={async () => {
                  const isCopied = await copyToClipboard(url);
                  notify(t(isCopied ? 'CopiedToClipboard' : 'CopyFailed'), isCopied ? 'ok' : 'error');
                }}
              >
                <Copy className="h-3.5 w-3.5" />
                {t('CopyLink')}
              </button>
              <a href={url} target="_blank" rel="noopener noreferrer" className="rl-btn">
                <ExternalLink className="h-3.5 w-3.5" />
                {t('OpenPublicPage')}
              </a>
              <button type="button" disabled={isBusy} className="rl-btn" title={t('RotateTokenHint')} onClick={() => void share(true, true)}>
                <RefreshCw className="h-3.5 w-3.5" />
                {t('RotateToken')}
              </button>
            </div>
          </div>
        )}

        <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <div className="space-y-1.5">
            <span className="rl-label block">{t('ExpirationLabel')}</span>
            <SelectDropdown
              value={expiry}
              onChange={setExpiry}
              options={[
                ...(hasExpiry ? [{ value: KEEP, label: t('ExpireUnchanged') }] : []),
                { value: '0', label: t('ExpireNever') },
                { value: '24', label: t('Expire24h') },
                { value: '168', label: t('Expire7d') },
                { value: '720', label: t('Expire30d') },
              ]}
              ariaLabel={t('ExpirationLabel')}
              className="w-full"
            />
          </div>
          <div className="space-y-1.5">
            <span className="rl-label block">{t('MaxPublicWindow')}</span>
            <SelectDropdown value={maxRange} onChange={setMaxRange} options={['15m', '1h', '6h', '24h', '7d'].map((id) => ({ value: id, label: t(`Range${id}`) }))} ariaLabel={t('MaxPublicWindow')} className="w-full" />
          </div>
        </div>

        <label className="flex items-center gap-2.5 select-none">
          <Checkbox checked={allowsRange} onChange={() => setAllowsRange((v) => !v)} ariaLabel={t('AllowPublicRangeSelect')} />
          <span>{t('AllowPublicRangeSelect')}</span>
        </label>
      </div>
    </SlideOverDrawer>
  );
};
