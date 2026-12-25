import React, { useState } from 'react';
import { BellRing, Eye, Globe, Info, Loader2, type LucideIcon, Mail, Plus, Send, Trash2 } from 'lucide-react';
import type {
  EmailNotificationConfigDto,
  NotificationBundleResponse,
  NotificationChannelDto,
  NotificationChannelType,
  NotificationDeliveryDto,
  TelegramNotificationConfigDto,
  WebhookNotificationConfigDto,
} from '../types';
import { apiMutate, formatApiError } from '../lib/api';
import { formatDuration } from '../lib/format';
import { type Translate, usePrefs } from '../lib/i18n';
import { getSeverityLabel } from '../lib/telemetry';
import { WEBHOOK_TEMPLATES } from '../lib/webhookTemplates';
import { Field, FieldGroup, FormError, PasswordInput } from './FormFields';
import { SelectDropdown } from './SelectDropdown';
import { Checkbox, FilterChip, type Notify, SlideOverDrawer } from './UiPrimitives';

export const CHANNEL_TYPES: Record<NotificationChannelType, { icon: LucideIcon; labelKey: string }> = {
  Email: { icon: Mail, labelKey: 'EmailChannelTitle' },
  Webhook: { icon: Globe, labelKey: 'WebhookChannelTitle' },
  Telegram: { icon: Send, labelKey: 'TelegramChannelTitle' },
};
export const CHANNEL_SEVERITIES = ['Info', 'Warning', 'Critical'] as const;
export const MAX_COOLDOWN_MINUTES = 10_080;

export const clampCooldown = (value: string): number => Math.max(0, Math.min(MAX_COOLDOWN_MINUTES, Math.round(Number(value) || 0)));

const FORM_ID = 'rl-channel-form';
const EMAIL: EmailNotificationConfigDto = {
  enabled: true, host: '', port: 587, useSsl: true, username: '', password: '', fromAddress: '', fromName: 'RuntimeLens', recipients: '', subjectPrefix: '[RuntimeLens]', dashboardBaseUrl: '', minimumSeverity: 'Warning',
};
const WEBHOOK: WebhookNotificationConfigDto = {
  enabled: true, url: '', httpMethod: 'POST', authType: 'None', authHeaderName: 'X-API-Key', authToken: '', customHeaders: {}, customPayloadTemplate: '', timeoutSeconds: 10, minimumSeverity: 'Warning',
};
const TELEGRAM: TelegramNotificationConfigDto = { enabled: true, botToken: '', chatId: '', messageThreadId: null, disableNotification: false, dashboardBaseUrl: '', minimumSeverity: 'Warning' };

export const createChannel = (type: NotificationChannelType): NotificationChannelDto => ({ id: '', name: '', type, enabled: true, minimumSeverity: 'Warning', cooldownMinutes: null, serviceFilter: [] });

interface Draft extends NotificationChannelDto {
  email: EmailNotificationConfigDto;
  webhook: WebhookNotificationConfigDto;
  telegram: TelegramNotificationConfigDto;
}

/** All kinds of settings stay in the draft, so switching the type loses nothing. */
const createDraft = (channel: NotificationChannelDto): Draft => ({
  ...channel,
  serviceFilter: channel.serviceFilter ?? [],
  email: { ...EMAIL, ...channel.email },
  webhook: { ...WEBHOOK, ...channel.webhook },
  telegram: { ...TELEGRAM, ...channel.telegram },
});

function findMissing({ name, type, email, webhook, telegram }: Draft): string | null {
  if (!name.trim()) return 'ChannelNameLabel';
  if (type === 'Email') return !email.host.trim() ? 'SmtpHost' : !email.fromAddress.trim() ? 'FromAddress' : !email.recipients.trim() ? 'RecipientsLabel' : null;
  if (type === 'Webhook') return !webhook.url.trim() ? 'EndpointUrl' : webhook.authType !== 'None' && !webhook.authToken && !webhook.hasAuthToken ? 'AuthTokenLabel' : null;
  return !telegram.botToken && !telegram.hasBotToken ? 'BotTokenLabel' : !telegram.chatId.trim() ? 'ChatIdLabel' : null;
}

export function describeDelivery(result: NotificationDeliveryDto, t: Translate): string {
  return result.success ? `${t('TestDeliveryOk')} (${formatDuration(result.durationMs)})` : `${t('TestDeliveryFailed')}: ${result.errorMessage || t('RequestFailed')}`;
}

const Toggle: React.FC<{ checked: boolean; label: string; hint?: string; onChange: (checked: boolean) => void }> = ({ checked, label, hint, onChange }) => (
  <label className="flex items-start gap-2.5 text-xs select-none">
    <span className="mt-px">
      <Checkbox checked={checked} onChange={() => onChange(!checked)} ariaLabel={label} />
    </span>
    <span className="min-w-0">
      {label}
      {hint && <span className="mt-0.5 block text-2xs leading-snug text-ink-muted">{hint}</span>}
    </span>
  </label>
);

interface DrawerProps {
  channel: NotificationChannelDto;
  services: string[];
  defaultCooldownMinutes: number;
  notify: Notify;
  onClose: () => void;
  onSaved: (bundle: NotificationBundleResponse) => void;
  onTested: (deliveries: NotificationDeliveryDto[]) => void;
  onPreview: (email: EmailNotificationConfigDto) => void;
}

export const NotificationChannelDrawer: React.FC<DrawerProps> = ({ channel, services, defaultCooldownMinutes, notify, onClose, onSaved, onTested, onPreview }) => {
  const { t } = usePrefs();
  const isNew = !channel.id;
  const [draft, setDraft] = useState<Draft>(() => createDraft(channel));
  const [cooldown, setCooldown] = useState(channel.cooldownMinutes == null ? '' : String(channel.cooldownMinutes));
  const [headers, setHeaders] = useState(() => Object.entries(draft.webhook.customHeaders).map(([key, value]) => ({ key, value })));
  const [customService, setCustomService] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState<'save' | 'test' | null>(null);

  const change = (patch: Partial<Draft>) => setDraft((d) => ({ ...d, ...patch }));
  const isSelected = (service: string) => draft.serviceFilter.some((s) => s.toLowerCase() === service.toLowerCase());
  const choices = Array.from(new Set([...services, ...draft.serviceFilter])).sort((a, b) => a.localeCompare(b));
  const addService = () => {
    const name = customService.trim();
    if (name && !isSelected(name)) change({ serviceFilter: [...draft.serviceFilter, name] });
    setCustomService('');
  };

  const createPayload = (): NotificationChannelDto => ({
    ...draft,
    name: draft.name.trim(),
    cooldownMinutes: cooldown.trim() === '' ? null : clampCooldown(cooldown),
    email: draft.type === 'Email' ? draft.email : null,
    webhook: draft.type === 'Webhook' ? { ...draft.webhook, customHeaders: Object.fromEntries(headers.filter((h) => h.key.trim()).map((h) => [h.key.trim(), h.value])) } : null,
    telegram: draft.type === 'Telegram' ? draft.telegram : null,
  });

  const run = async (kind: 'save' | 'test', action: () => Promise<void>) => {
    const missing = findMissing(draft);
    if (missing) {
      setError(t('FieldRequired', { field: t(missing) }));
      return;
    }
    setError('');
    setBusy(kind);
    try {
      await action();
    } catch (failure) {
      setError(formatApiError(failure, t('RequestFailed')));
    } finally {
      setBusy(null);
    }
  };
  const save = () => run('save', async () => onSaved(await apiMutate<NotificationBundleResponse>(isNew ? 'POST' : 'PUT', `/api/alerts/notifications/channels${isNew ? '' : `/${encodeURIComponent(channel.id)}`}`, createPayload())));
  const test = () =>
    run('test', async () => {
      const { result, recentDeliveries } = await apiMutate<{ result: NotificationDeliveryDto; recentDeliveries: NotificationDeliveryDto[] }>('POST', '/api/alerts/notifications/test', { channelId: channel.id || undefined, channelConfig: createPayload() });
      onTested(recentDeliveries ?? []);
      if (result.success) notify(describeDelivery(result, t), 'ok');
      else setError(describeDelivery(result, t));
    });

  return (
    <SlideOverDrawer
      open
      size="lg"
      onClose={onClose}
      closeDisabled={busy === 'save'}
      icon={<BellRing className="h-4 w-4" />}
      title={t(isNew ? 'AddChannelTitle' : 'EditChannelTitle')}
      footer={
        <div className="flex flex-wrap items-center gap-2">
          <button type="button" className="rl-btn me-auto" disabled={busy !== null} onClick={() => void test()}>
            {busy === 'test' ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Send className="h-3.5 w-3.5" />}
            {t(busy === 'test' ? 'SendingTest' : 'SendTest')}
          </button>
          <button type="button" className="rl-btn" disabled={busy === 'save'} onClick={onClose}>
            {t('Cancel')}
          </button>
          <button type="submit" form={FORM_ID} className="rl-btn-primary" disabled={busy !== null}>
            {t(busy === 'save' ? 'Saving' : 'Save')}
          </button>
        </div>
      }
    >
      <form
        id={FORM_ID}
        noValidate
        className="space-y-5"
        onSubmit={(event) => {
          event.preventDefault();
          void save();
        }}
      >
        <FormError message={error} />
        {isNew && (
          <FieldGroup label={t('ChannelTypeLabel')}>
            <div className="grid grid-cols-1 gap-2 sm:grid-cols-3">
              {(Object.keys(CHANNEL_TYPES) as NotificationChannelType[]).map((type) => {
                const { icon: Icon, labelKey } = CHANNEL_TYPES[type];
                return (
                  <button
                    key={type}
                    type="button"
                    aria-pressed={draft.type === type}
                    onClick={() => change({ type })}
                    className={`flex items-center gap-2 rounded-xl border p-3 text-start text-xs font-medium transition-colors ${draft.type === type ? 'border-brand bg-brand-soft text-brand' : 'border-borderc-subtle bg-surface-2 text-ink-secondary hover:border-borderc-strong'}`}
                  >
                    <Icon className="h-4 w-4 shrink-0" aria-hidden />
                    {t(labelKey)}
                  </button>
                );
              })}
            </div>
          </FieldGroup>
        )}

        <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
          <Field label={t('ChannelNameLabel')} className="sm:col-span-2">
            <input type="text" autoFocus maxLength={80} className="rl-input w-full" value={draft.name} onChange={(event) => change({ name: event.target.value })} />
          </Field>
          <FieldGroup label={t('MinSeverity')}>
            <SelectDropdown
              value={draft.minimumSeverity}
              options={CHANNEL_SEVERITIES.map((id) => ({ value: id, label: getSeverityLabel(id, t) }))}
              onChange={(value) => change({ minimumSeverity: value as Draft['minimumSeverity'] })}
              ariaLabel={t('MinSeverity')}
              className="w-full"
            />
          </FieldGroup>
          <Field label={t('ChannelCooldownLabel')} hint={t('ChannelCooldownHint', { minutes: defaultCooldownMinutes })}>
            <input type="number" min={0} max={MAX_COOLDOWN_MINUTES} className="rl-input w-full" placeholder={String(defaultCooldownMinutes)} value={cooldown} onChange={(event) => setCooldown(event.target.value)} />
          </Field>
        </div>

        <div className="border-t border-borderc-subtle pt-5">
          {draft.type === 'Email' && <EmailFields value={draft.email} onChange={(patch) => change({ email: { ...draft.email, ...patch } })} onPreview={() => onPreview(draft.email)} />}
          {draft.type === 'Webhook' && <WebhookFields value={draft.webhook} onChange={(patch) => change({ webhook: { ...draft.webhook, ...patch } })} headers={headers} onHeadersChange={setHeaders} />}
          {draft.type === 'Telegram' && <TelegramFields value={draft.telegram} onChange={(patch) => change({ telegram: { ...draft.telegram, ...patch } })} />}
        </div>

        <FieldGroup label={t('ChannelServiceFilterLabel')} hint={draft.serviceFilter.length === 0 ? t('ChannelServiceFilterHint') : undefined} className="border-t border-borderc-subtle pt-5">
          {choices.length > 0 && (
            <div className="flex max-h-40 flex-wrap gap-1.5 overflow-y-auto">
              {choices.map((service) => (
                <FilterChip key={service} active={isSelected(service)} onClick={() => change({ serviceFilter: isSelected(service) ? draft.serviceFilter.filter((s) => s.toLowerCase() !== service.toLowerCase()) : [...draft.serviceFilter, service] })}>
                  {service}
                </FilterChip>
              ))}
            </div>
          )}
          <div className="flex gap-2">
            <input
              type="text"
              className="rl-input flex-1"
              placeholder={t('AddServiceNamePlaceholder')}
              aria-label={t('AddServiceNamePlaceholder')}
              value={customService}
              onChange={(event) => setCustomService(event.target.value)}
              onKeyDown={(event) => {
                if (event.key !== 'Enter') return;
                event.preventDefault();
                addService();
              }}
            />
            <button type="button" className="rl-btn" onClick={addService} disabled={!customService.trim()}>
              <Plus className="h-3.5 w-3.5" />
              {t('Add')}
            </button>
          </div>
        </FieldGroup>

        <Toggle checked={draft.enabled} label={t('ChannelEnabled')} hint={t('ChannelEnabledHint')} onChange={(enabled) => change({ enabled })} />
      </form>
    </SlideOverDrawer>
  );
};

interface FieldsProps<T> {
  value: T;
  onChange: (patch: Partial<T>) => void;
}

const EmailFields: React.FC<FieldsProps<EmailNotificationConfigDto> & { onPreview: () => void }> = ({ value, onChange, onPreview }) => {
  const { t } = usePrefs();
  return (
    <div className="grid grid-cols-1 gap-4 sm:grid-cols-3">
      <Field label={t('SmtpHost')} className="sm:col-span-2">
        <input type="text" className="rl-input w-full" placeholder="smtp.example.com" value={value.host} onChange={(event) => onChange({ host: event.target.value })} />
      </Field>
      <Field label={t('SmtpPort')}>
        <input type="number" min={1} max={65535} className="rl-input w-full" value={value.port || ''} onChange={(event) => onChange({ port: Number(event.target.value) })} />
      </Field>
      <Field label={t('SmtpUsername')}>
        <input type="text" autoComplete="off" className="rl-input w-full" value={value.username} onChange={(event) => onChange({ username: event.target.value })} />
      </Field>
      <Field label={t('SmtpPassword')} className="sm:col-span-2">
        <PasswordInput autoComplete="new-password" placeholder={value.hasPassword ? t('SecretSavedHint') : ''} value={value.password} onChange={(event) => onChange({ password: event.target.value })} className="h-8" />
      </Field>
      <Toggle checked={value.useSsl} label={t('UseSslTls')} hint={t('SmtpStartTlsHint')} onChange={(useSsl) => onChange({ useSsl })} />
      <Field label={t('FromAddress')}>
        <input type="email" className="rl-input w-full" placeholder="alerts@example.com" value={value.fromAddress} onChange={(event) => onChange({ fromAddress: event.target.value })} />
      </Field>
      <Field label={t('FromName')}>
        <input type="text" className="rl-input w-full" value={value.fromName} onChange={(event) => onChange({ fromName: event.target.value })} />
      </Field>
      <Field label={t('RecipientsLabel')} hint={t('RecipientsHint')} className="sm:col-span-2">
        <input type="text" className="rl-input w-full" placeholder="oncall@example.com, team@example.com" value={value.recipients} onChange={(event) => onChange({ recipients: event.target.value })} />
      </Field>
      <Field label={t('SubjectPrefix')}>
        <input type="text" className="rl-input w-full" value={value.subjectPrefix} onChange={(event) => onChange({ subjectPrefix: event.target.value })} />
      </Field>
      <DashboardUrlField value={value.dashboardBaseUrl} onChange={(dashboardBaseUrl) => onChange({ dashboardBaseUrl })} className="sm:col-span-2" />
      <div className="flex items-end">
        <button type="button" className="rl-btn w-full" onClick={onPreview}>
          <Eye className="h-3.5 w-3.5" />
          {t('PreviewEmailTemplate')}
        </button>
      </div>
    </div>
  );
};

const DashboardUrlField: React.FC<{ value: string; onChange: (value: string) => void; className?: string }> = ({ value, onChange, className }) => {
  const { t } = usePrefs();
  return (
    <Field label={t('DashboardUrlLabel')} hint={t('DashboardUrlHint')} className={className}>
      <input type="url" className="rl-input w-full" placeholder="https://monitoring.example.com/runtimelens" value={value} onChange={(event) => onChange(event.target.value)} />
    </Field>
  );
};

interface HeaderPair {
  key: string;
  value: string;
}

const WebhookFields: React.FC<FieldsProps<WebhookNotificationConfigDto> & { headers: HeaderPair[]; onHeadersChange: (headers: HeaderPair[]) => void }> = ({ value, onChange, headers, onHeadersChange }) => {
  const { t } = usePrefs();
  const changeHeader = (index: number, patch: Partial<HeaderPair>) => onHeadersChange(headers.map((h, i) => (i === index ? { ...h, ...patch } : h)));
  return (
    <div className="space-y-4">
      <div className="grid grid-cols-1 gap-4 sm:grid-cols-4">
        <Field label={t('EndpointUrl')} className="sm:col-span-3">
          <input type="url" className="rl-input w-full" placeholder="https://" value={value.url} onChange={(event) => onChange({ url: event.target.value })} />
        </Field>
        <FieldGroup label={t('HttpMethodLabel')}>
          <SelectDropdown value={value.httpMethod} options={['POST', 'PUT', 'PATCH'].map((id) => ({ value: id, label: id }))} onChange={(httpMethod) => onChange({ httpMethod: httpMethod as WebhookNotificationConfigDto['httpMethod'] })} ariaLabel={t('HttpMethodLabel')} className="w-full" />
        </FieldGroup>
        <FieldGroup label={t('AuthTypeLabel')} className="sm:col-span-2">
          <SelectDropdown
            value={value.authType}
            options={[
              { value: 'None', label: t('AuthNone') },
              { value: 'Bearer', label: t('AuthBearer') },
              { value: 'Basic', label: t('AuthBasic') },
              { value: 'ApiKeyHeader', label: t('AuthApiKey') },
            ]}
            onChange={(authType) => onChange({ authType: authType as WebhookNotificationConfigDto['authType'] })}
            ariaLabel={t('AuthTypeLabel')}
            className="w-full"
          />
        </FieldGroup>
        <Field label={t('TimeoutSec')} className="sm:col-span-2">
          <input type="number" min={2} max={30} className="rl-input w-full" value={value.timeoutSeconds || ''} onChange={(event) => onChange({ timeoutSeconds: Number(event.target.value) })} />
        </Field>
        {value.authType === 'ApiKeyHeader' && (
          <Field label={t('AuthHeaderName')} className="sm:col-span-2">
            <input type="text" className="rl-input w-full font-mono" value={value.authHeaderName} onChange={(event) => onChange({ authHeaderName: event.target.value })} />
          </Field>
        )}
        {value.authType !== 'None' && (
          <Field label={t('AuthTokenLabel')} className={value.authType === 'ApiKeyHeader' ? 'sm:col-span-2' : 'sm:col-span-4'}>
            <PasswordInput autoComplete="off" placeholder={value.hasAuthToken ? t('SecretSavedHint') : ''} value={value.authToken} onChange={(event) => onChange({ authToken: event.target.value })} className="h-8" />
          </Field>
        )}
      </div>

      <FieldGroup label={t('CustomHeadersLabel')}>
        {headers.map((header, index) => (
          <div key={index} className="flex items-center gap-2">
            <input type="text" className="rl-input w-0 flex-1 font-mono" placeholder="X-Header" aria-label={t('HeaderName')} value={header.key} onChange={(event) => changeHeader(index, { key: event.target.value })} />
            <input type="text" className="rl-input w-0 flex-1 font-mono" aria-label={t('Value')} value={header.value} onChange={(event) => changeHeader(index, { value: event.target.value })} />
            <button type="button" className="rl-btn-danger w-8 px-0" aria-label={t('Delete')} title={t('Delete')} onClick={() => onHeadersChange(headers.filter((_, i) => i !== index))}>
              <Trash2 className="h-3.5 w-3.5" />
            </button>
          </div>
        ))}
        <button type="button" className="rl-btn" onClick={() => onHeadersChange([...headers, { key: '', value: '' }])}>
          <Plus className="h-3.5 w-3.5" />
          {t('AddHeader')}
        </button>
      </FieldGroup>

      <FieldGroup label={t('PayloadTemplateLabel')} hint={t('PayloadTemplateHint')}>
        <div className="flex flex-wrap gap-1.5">
          {WEBHOOK_TEMPLATES.map((template) => (
            <FilterChip key={template.id} active={value.customPayloadTemplate === template.content} onClick={() => onChange({ customPayloadTemplate: template.content })}>
              {template.label}
            </FilterChip>
          ))}
        </div>
        <textarea
          rows={6}
          dir="ltr"
          spellCheck={false}
          aria-label={t('PayloadTemplateLabel')}
          placeholder={'{ "text": "[{{severity}}] {{ruleName}}: {{message}}" }'}
          className="w-full rounded-lg border border-borderc-subtle bg-surface-2 p-2.5 font-mono text-2xs leading-relaxed focus:border-brand focus:ring-2 focus:ring-brand/25 focus:outline-none"
          value={value.customPayloadTemplate}
          onChange={(event) => onChange({ customPayloadTemplate: event.target.value })}
        />
      </FieldGroup>
    </div>
  );
};

const TelegramFields: React.FC<FieldsProps<TelegramNotificationConfigDto>> = ({ value, onChange }) => {
  const { t } = usePrefs();
  return (
    <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
      <Field label={t('BotTokenLabel')} hint={t('BotTokenHint')} className="sm:col-span-2">
        <PasswordInput autoComplete="off" placeholder={value.hasBotToken ? t('SecretSavedHint') : ''} value={value.botToken} onChange={(event) => onChange({ botToken: event.target.value })} className="h-8" />
      </Field>
      <Field label={t('ChatIdLabel')} hint={t('ChatIdHint')}>
        <input type="text" className="rl-input w-full" placeholder="-1001234567890" value={value.chatId} onChange={(event) => onChange({ chatId: event.target.value })} />
      </Field>
      <Field label={t('ThreadIdLabel')}>
        <input type="number" min={0} className="rl-input w-full" value={value.messageThreadId ?? ''} onChange={(event) => onChange({ messageThreadId: event.target.value ? Number(event.target.value) : null })} />
      </Field>
      <DashboardUrlField value={value.dashboardBaseUrl} onChange={(dashboardBaseUrl) => onChange({ dashboardBaseUrl })} className="sm:col-span-2" />
      <Toggle checked={value.disableNotification} label={t('SilentNotification')} onChange={(disableNotification) => onChange({ disableNotification })} />
      <p className="flex items-start gap-2 text-2xs leading-relaxed text-ink-muted sm:col-span-2">
        <Info className="mt-px h-3.5 w-3.5 shrink-0" aria-hidden />
        {t('TelegramApiComplianceHint')}
      </p>
    </div>
  );
};
