import React, { useEffect, useState } from 'react';
import { BellRing, CheckCircle2, Eye, Loader2, Pencil, Plus, Send, Trash2, XCircle } from 'lucide-react';
import type { EmailNotificationConfigDto, NotificationBundleResponse, NotificationChannelDto, NotificationChannelType, NotificationDeliveryDto } from '../types';
import { apiMutate, formatApiError } from '../lib/api';
import { formatDuration, formatNumber, formatTimestamp } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { getSeverityLabel } from '../lib/telemetry';
import { useQuery } from '../lib/useQuery';
import { CHANNEL_TYPES, clampCooldown, createChannel, describeDelivery, MAX_COOLDOWN_MINUTES, NotificationChannelDrawer } from './NotificationChannelDrawer';
import { Badge, Checkbox, ConfirmModal, EmptyState, type Notify, Panel, QueryView, SlideOverDrawer } from './UiPrimitives';

const CHANNELS_PATH = '/api/alerts/notifications/channels';

export const NotificationChannelsPanel: React.FC<{ onNotify: Notify }> = ({ onNotify }) => {
  const { t } = usePrefs();
  const query = useQuery<NotificationBundleResponse>('/api/alerts/notifications');
  const services = useQuery<{ services: string[] }>('/api/services');
  const [edited, setEdited] = useState<NotificationChannelDto | null>(null);
  const [deleted, setDeleted] = useState<NotificationChannelDto | null>(null);
  const [pending, setPending] = useState('');
  const [preview, setPreview] = useState<{ subject: string; html: string } | null>(null);

  const setBundle = (bundle: NotificationBundleResponse) => query.mutate(() => bundle);
  const setDeliveries = (recentDeliveries: NotificationDeliveryDto[]) => query.mutate((bundle) => ({ ...bundle, recentDeliveries }));
  const attempt = async (id: string, action: () => Promise<void>) => {
    setPending(id);
    try {
      await action();
    } catch (error) {
      onNotify(formatApiError(error, t('RequestFailed')), 'error');
    } finally {
      setPending('');
    }
  };

  const toggle = (channel: NotificationChannelDto) =>
    attempt(channel.id, async () => setBundle(await apiMutate<NotificationBundleResponse>('PUT', `${CHANNELS_PATH}/${encodeURIComponent(channel.id)}`, { ...channel, enabled: !channel.enabled })));
  const sendTest = (channel: NotificationChannelDto) =>
    attempt(channel.id, async () => {
      const { result, recentDeliveries } = await apiMutate<{ result: NotificationDeliveryDto; recentDeliveries: NotificationDeliveryDto[] }>('POST', '/api/alerts/notifications/test', { channelId: channel.id });
      setDeliveries(recentDeliveries ?? []);
      onNotify(describeDelivery(result, t), result.success ? 'ok' : 'error');
    });
  const remove = (channel: NotificationChannelDto) =>
    attempt(channel.id, async () => {
      setBundle(await apiMutate<NotificationBundleResponse>('DELETE', `${CHANNELS_PATH}/${encodeURIComponent(channel.id)}`));
      onNotify(t('ChannelDeletedMsg'), 'ok');
    });
  const showPreview = (email: EmailNotificationConfigDto | null | undefined) => attempt('preview', async () => setPreview(await apiMutate<{ subject: string; html: string }>('POST', '/api/alerts/notifications/preview-email', email ?? {})));

  return (
    <QueryView query={query}>
      {({ channels, defaultCooldownMinutes, recentDeliveries }) => (
        <div className="space-y-4">
          <Panel
            title={t('NotificationChannelsTab')}
            subtitle={t('NotificationsSubtitle')}
            actions={
              channels.length > 0 && (
                <button type="button" className="rl-btn-primary" onClick={() => setEdited(createChannel('Email'))}>
                  <Plus className="h-3.5 w-3.5" />
                  {t('AddChannelBtn')}
                </button>
              )
            }
          >
            {channels.length === 0 ? (
              <EmptyState
                icon={<BellRing className="h-5 w-5" />}
                title={t('NoChannelsConfigured')}
                subtitle={t('NoChannelsConfiguredDesc')}
                action={
                  <div className="flex flex-wrap justify-center gap-2">
                    {(Object.keys(CHANNEL_TYPES) as NotificationChannelType[]).map((type) => {
                      const { icon: Icon, labelKey } = CHANNEL_TYPES[type];
                      return (
                        <button key={type} type="button" className="rl-btn" onClick={() => setEdited(createChannel(type))}>
                          <Icon className="h-3.5 w-3.5" />
                          {t(labelKey)}
                        </button>
                      );
                    })}
                  </div>
                }
              />
            ) : (
              <ul className="divide-y divide-borderc-subtle">
                {channels.map((channel) => {
                  const { icon: Icon, labelKey } = CHANNEL_TYPES[channel.type];
                  const cooldown = channel.cooldownMinutes ?? defaultCooldownMinutes;
                  return (
                    <li key={channel.id} className="flex flex-wrap items-center gap-3 px-4 py-3.5">
                      <Checkbox checked={channel.enabled} onChange={() => void toggle(channel)} ariaLabel={`${t('ChannelEnabled')}: ${channel.name}`} />
                      <Icon className="h-4 w-4 shrink-0 text-ink-muted" aria-hidden />
                      <div className={`min-w-0 flex-1 basis-56 ${channel.enabled ? '' : 'opacity-60'}`}>
                        <div className="flex flex-wrap items-center gap-2">
                          <span className="min-w-0 truncate text-[0.8125rem] font-semibold">{channel.name || t(labelKey)}</span>
                          <Badge tone="neutral">{t('SeverityFrom', { severity: getSeverityLabel(channel.minimumSeverity, t) })}</Badge>
                          {!channel.enabled && <Badge tone="neutral">{t('Disabled')}</Badge>}
                        </div>
                        <div className="mt-0.5 truncate text-2xs text-ink-muted" title={channel.targetSummary}>
                          {[
                            channel.targetSummary,
                            cooldown > 0 ? t('RepeatsAfter', { minutes: formatNumber(cooldown) }) : t('NoCooldownLabel'),
                            channel.serviceFilter.length > 0 ? channel.serviceFilter.join(', ') : '',
                          ]
                            .filter(Boolean)
                            .join(' · ')}
                        </div>
                      </div>
                      <div className="flex items-center gap-1.5">
                        {channel.type === 'Email' && <IconAction icon={<Eye className="h-3.5 w-3.5" />} label={t('PreviewEmailTemplate')} onClick={() => void showPreview(channel.email)} />}
                        <button type="button" className="rl-btn" disabled={pending !== ''} onClick={() => void sendTest(channel)}>
                          {pending === channel.id ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Send className="h-3.5 w-3.5" />}
                          {t('SendTest')}
                        </button>
                        <IconAction icon={<Pencil className="h-3.5 w-3.5" />} label={t('Edit')} onClick={() => setEdited(channel)} />
                        <IconAction danger icon={<Trash2 className="h-3.5 w-3.5" />} label={t('Delete')} onClick={() => setDeleted(channel)} />
                      </div>
                    </li>
                  );
                })}
              </ul>
            )}
            <CooldownSetting minutes={defaultCooldownMinutes} onSaved={setBundle} notify={onNotify} />
          </Panel>

          <Panel title={t('DeliveryLogTitle')}>
            {recentDeliveries.length === 0 ? <EmptyState icon={<Send className="h-5 w-5" />} title={t('NoDeliveriesYet')} /> : <DeliveryTable deliveries={recentDeliveries} />}
          </Panel>

          {edited && (
            <NotificationChannelDrawer
              channel={edited}
              services={services.data?.services ?? []}
              defaultCooldownMinutes={defaultCooldownMinutes}
              notify={onNotify}
              onClose={() => setEdited(null)}
              onTested={setDeliveries}
              onPreview={(email) => void showPreview(email)}
              onSaved={(bundle) => {
                setBundle(bundle);
                onNotify(t(edited.id ? 'ChannelUpdatedMsg' : 'ChannelCreatedMsg'), 'ok');
                setEdited(null);
              }}
            />
          )}
          <SlideOverDrawer open={preview !== null} onClose={() => setPreview(null)} size="lg" zIndexClass="z-[75]" icon={<Eye className="h-4 w-4" />} title={t('EmailPreviewTitle')} subtitle={preview?.subject} bodyClassName="">
            <iframe title={t('EmailPreviewTitle')} sandbox="" srcDoc={preview?.html} className="h-full w-full bg-white" />
          </SlideOverDrawer>
          <ConfirmModal
            open={deleted !== null}
            danger
            title={t('DeleteChannelTitle')}
            message={t('DeleteChannelConfirm', { name: deleted?.name ?? '' })}
            confirmLabel={t('Delete')}
            cancelLabel={t('Cancel')}
            onConfirm={() => {
              if (deleted) void remove(deleted);
              setDeleted(null);
            }}
            onCancel={() => setDeleted(null)}
          />
        </div>
      )}
    </QueryView>
  );
};

const IconAction: React.FC<{ icon: React.ReactNode; label: string; danger?: boolean; onClick: () => void }> = ({ icon, label, danger, onClick }) => (
  <button type="button" className={`${danger ? 'rl-btn-danger' : 'rl-btn'} w-8 px-0`} onClick={onClick} title={label} aria-label={label}>
    {icon}
  </button>
);

const CooldownSetting: React.FC<{ minutes: number; onSaved: (bundle: NotificationBundleResponse) => void; notify: Notify }> = ({ minutes, onSaved, notify }) => {
  const { t } = usePrefs();
  const [value, setValue] = useState(String(minutes));
  const [isSaving, setIsSaving] = useState(false);
  useEffect(() => setValue(String(minutes)), [minutes]);

  const save = async (event: React.FormEvent) => {
    event.preventDefault();
    setIsSaving(true);
    try {
      onSaved(await apiMutate<NotificationBundleResponse>('PUT', '/api/alerts/notifications/settings', { defaultCooldownMinutes: clampCooldown(value) }));
      notify(t('CooldownSavedMsg'), 'ok');
    } catch (error) {
      notify(formatApiError(error, t('RequestFailed')), 'error');
    } finally {
      setIsSaving(false);
    }
  };
  return (
    <form onSubmit={(event) => void save(event)} className="flex flex-wrap items-center gap-x-3 gap-y-2 border-t border-borderc-subtle px-4 py-3">
      <label className="flex min-w-0 items-center gap-2 text-xs">
        {t('RepeatCooldownLabel')}
        <input type="number" min={0} max={MAX_COOLDOWN_MINUTES} value={value} onChange={(event) => setValue(event.target.value)} className="rl-input h-7 w-20 px-2" />
        <span className="text-ink-muted">{t('MinutesUnitShort')}</span>
      </label>
      {clampCooldown(value) !== minutes && (
        <button type="submit" className="rl-btn-primary h-7" disabled={isSaving}>
          {t('Save')}
        </button>
      )}
      <span className="min-w-0 flex-1 basis-64 text-2xs leading-snug text-ink-muted">{t('RepeatCooldownHint')}</span>
    </form>
  );
};

const DeliveryTable: React.FC<{ deliveries: NotificationDeliveryDto[] }> = ({ deliveries }) => {
  const { t } = usePrefs();
  return (
    <div className="overflow-x-auto">
      <table className="rl-table">
        <thead>
          <tr>
            <th>{t('ColDate')}</th>
            <th>{t('ColChannel')}</th>
            <th>{t('Rule')}</th>
            <th>{t('ColTarget')}</th>
            <th>{t('ColStatus')}</th>
            <th className="text-end">{t('ColDuration')}</th>
          </tr>
        </thead>
        <tbody>
          {deliveries.map((delivery) => (
            <tr key={delivery.id}>
              <td className="whitespace-nowrap text-ink-muted tabular-nums">{formatTimestamp(delivery.timestampUtc, false)}</td>
              <td className="max-w-48 truncate font-medium">{delivery.channelName || delivery.channel}</td>
              <td className="max-w-56 truncate" title={delivery.ruleName}>
                {delivery.isTest ? <Badge tone="info">{t('TestMessage')}</Badge> : delivery.ruleName}
              </td>
              <td className="max-w-56 truncate text-ink-secondary" title={delivery.target}>
                {delivery.target || '—'}
              </td>
              <td className="min-w-40">
                <span className={`inline-flex items-center gap-1.5 ${delivery.success ? 'text-ok-ink' : 'text-crit-ink'}`}>
                  {delivery.success ? <CheckCircle2 className="h-3.5 w-3.5" aria-hidden /> : <XCircle className="h-3.5 w-3.5" aria-hidden />}
                  {t(delivery.success ? 'DeliverySent' : 'DeliveryFailed')}
                  {delivery.statusCode ? ` (${delivery.statusCode})` : ''}
                </span>
                {delivery.errorMessage && <div className="mt-0.5 max-w-80 text-2xs break-words text-ink-secondary">{delivery.errorMessage}</div>}
              </td>
              <td className="text-end whitespace-nowrap text-ink-muted tabular-nums">{formatDuration(delivery.durationMs)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
};
