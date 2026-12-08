import React, { useCallback, useEffect, useMemo, useState } from 'react';
import {
  BellRing,
  Boxes,
  CheckCircle2,
  Clock,
  Edit3,
  Eye,
  EyeOff,
  FileCode2,
  Globe,
  Info,
  Loader2,
  Mail,
  Plus,
  RefreshCw,
  Save,
  Send,
  Sparkles,
  Trash2,
  X,
  XCircle,
} from 'lucide-react';
import type {
  EmailNotificationConfigDto,
  NotificationBundleResponse,
  NotificationChannelDto,
  NotificationChannelType,
  NotificationDeliveryDto,
  TelegramNotificationConfigDto,
  WebhookNotificationConfigDto,
} from '../types';
import {
  apiGet,
  apiMutate,
  formatApiError,
  formatDuration,
  formatTimestamp,
  isAbortError,
} from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { Badge, ConfirmModal, EmptyState, ErrorState, LoadingState, SlideOverDrawer } from './UiPrimitives';
import { SelectDropdown } from './SelectDropdown';

interface NotificationChannelsPanelProps {
  onNotify: (msg: string, tone?: 'ok' | 'error' | 'info') => void;
}

interface HeaderPair {
  key: string;
  value: string;
}

const SLACK_WEBHOOK_TEMPLATE = JSON.stringify(
  {
    text: '*[{{severity}}] {{ruleName}}* (`{{serviceName}}`)',
    blocks: [
      {
        type: 'header',
        text: { type: 'plain_text', text: '[{{severity}}] {{ruleName}}' },
      },
      {
        type: 'section',
        text: { type: 'mrkdwn', text: '*Service:* `{{serviceName}}`  |  *State:* `{{state}}`\n{{message}}' },
      },
      {
        type: 'context',
        elements: [{ type: 'mrkdwn', text: 'Trace: `{{traceId}}` · {{timestampUtc}}' }],
      },
    ],
  },
  null,
  2
);

// Official Microsoft Teams Workflows (Power Automate) Adaptive Card v1.5 envelope
const TEAMS_WORKFLOWS_TEMPLATE = JSON.stringify(
  {
    type: 'message',
    attachments: [
      {
        contentType: 'application/vnd.microsoft.card.adaptive',
        contentUrl: null,
        content: {
          $schema: 'http://adaptivecards.io/schemas/adaptive-card.json',
          type: 'AdaptiveCard',
          version: '1.5',
          body: [
            {
              type: 'TextBlock',
              text: '[{{severity}}] {{ruleName}}',
              weight: 'Bolder',
              size: 'Medium',
              wrap: true,
            },
            {
              type: 'FactSet',
              facts: [
                { title: 'Service', value: '{{serviceName}}' },
                { title: 'State', value: '{{state}}' },
                { title: 'Trace ID', value: '{{traceId}}' },
                { title: 'UTC', value: '{{timestampUtc}}' },
              ],
            },
            {
              type: 'TextBlock',
              text: '{{message}}',
              wrap: true,
            },
          ],
        },
      },
    ],
  },
  null,
  2
);

const DISCORD_WEBHOOK_TEMPLATE = `{
  "embeds": [
    {
      "title": "[{{severity}}] {{ruleName}}",
      "description": "{{message}}",
      "color": {{severityColorInt}},
      "fields": [
        { "name": "Service", "value": "{{serviceName}}", "inline": true },
        { "name": "State", "value": "{{state}}", "inline": true },
        { "name": "Trace ID", "value": "{{traceId}}", "inline": false }
      ],
      "timestamp": "{{timestampUtc}}"
    }
  ]
}`;

const SwitchToggle: React.FC<{
  checked: boolean;
  onChange: (next: boolean) => void;
  label?: string;
  disabled?: boolean;
}> = ({ checked, onChange, label, disabled }) => (
  <button
    type="button"
    role="switch"
    aria-checked={checked}
    aria-label={label}
    disabled={disabled}
    onClick={() => !disabled && onChange(!checked)}
    className={`relative inline-flex h-5 w-9 shrink-0 items-center rounded-full transition-colors focus:outline-none focus:ring-2 focus:ring-brand/30 disabled:opacity-50 ${checked ? 'bg-emerald-500' : 'bg-surface-3 border border-borderc-strong'
      }`}
  >
    <span
      className={`inline-block h-3.5 w-3.5 rounded-full bg-white shadow transition-transform ${checked
          ? 'translate-x-[18px] rtl:-translate-x-[18px]'
          : 'translate-x-0.5 rtl:-translate-x-0.5'
        }`}
    />
  </button>
);

function createEmptyEmail(): EmailNotificationConfigDto {
  return {
    enabled: true,
    host: '',
    port: 587,
    useSsl: true,
    username: '',
    password: '',
    hasPassword: false,
    fromAddress: '',
    fromName: 'RuntimeLens Alerts',
    recipients: '',
    subjectPrefix: '[RuntimeLens]',
    dashboardBaseUrl: '',
    minimumSeverity: 'Warning',
  };
}

function createEmptyWebhook(): WebhookNotificationConfigDto {
  return {
    enabled: true,
    url: '',
    httpMethod: 'POST',
    authType: 'None',
    authHeaderName: 'X-API-Key',
    authToken: '',
    hasAuthToken: false,
    customHeaders: {},
    customPayloadTemplate: '',
    timeoutSeconds: 10,
    minimumSeverity: 'Warning',
  };
}

function createEmptyTelegram(): TelegramNotificationConfigDto {
  return {
    enabled: true,
    botToken: '',
    hasBotToken: false,
    chatId: '',
    messageThreadId: null,
    disableNotification: false,
    dashboardBaseUrl: '',
    minimumSeverity: 'Warning',
  };
}

function createDraftChannel(type: NotificationChannelType): NotificationChannelDto {
  return {
    id: '',
    name: '',
    type,
    enabled: true,
    minimumSeverity: 'Warning',
    cooldownMinutes: null,
    serviceFilter: [],
    email: type === 'Email' ? createEmptyEmail() : null,
    webhook: type === 'Webhook' ? createEmptyWebhook() : null,
    telegram: type === 'Telegram' ? createEmptyTelegram() : null,
  };
}

function channelVisual(type: NotificationChannelType) {
  if (type === 'Email') {
    return {
      Icon: Mail,
      boxCls: 'border-blue-500/30 bg-blue-500/10 text-blue-600 dark:text-blue-400',
      badgeCls: 'border-blue-500/25 bg-blue-500/10 text-blue-700 dark:text-blue-300',
    };
  }
  if (type === 'Webhook') {
    return {
      Icon: Globe,
      boxCls: 'border-violet-500/30 bg-violet-500/10 text-violet-600 dark:text-violet-400',
      badgeCls: 'border-violet-500/25 bg-violet-500/10 text-violet-700 dark:text-violet-300',
    };
  }
  return {
    Icon: Send,
    boxCls: 'border-cyan-500/30 bg-cyan-500/10 text-cyan-600 dark:text-cyan-400',
    badgeCls: 'border-cyan-500/25 bg-cyan-500/10 text-cyan-700 dark:text-cyan-300',
  };
}

function severityTone(sev: string): 'error' | 'warn' | 'info' {
  const s = (sev || '').toLowerCase();
  if (s === 'critical') return 'error';
  if (s === 'warning') return 'warn';
  return 'info';
}

export const NotificationChannelsPanel: React.FC<NotificationChannelsPanelProps> = ({ onNotify }) => {
  const { t } = usePrefs();

  const [channels, setChannels] = useState<NotificationChannelDto[]>([]);
  const [defaultCooldownMinutes, setDefaultCooldownMinutes] = useState<number>(15);
  const [cooldownDraft, setCooldownDraft] = useState<string>('15');
  const [savingCooldown, setSavingCooldown] = useState(false);

  const [deliveries, setDeliveries] = useState<NotificationDeliveryDto[]>([]);
  const [availableServices, setAvailableServices] = useState<string[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  const [togglingId, setTogglingId] = useState<string | null>(null);
  const [testingId, setTestingId] = useState<string | null>(null);
  const [deleteTarget, setDeleteTarget] = useState<NotificationChannelDto | null>(null);

  // Add / Edit Modal State
  const [modalOpen, setModalOpen] = useState(false);
  const [editingId, setEditingId] = useState<string | null>(null);
  const [draft, setDraft] = useState<NotificationChannelDto>(() => createDraftChannel('Email'));
  const [useCustomCooldown, setUseCustomCooldown] = useState(false);
  const [customCooldownStr, setCustomCooldownStr] = useState('15');
  const [headersList, setHeadersList] = useState<HeaderPair[]>([]);
  const [customServiceInput, setCustomServiceInput] = useState('');
  const [showSecret, setShowSecret] = useState(false);
  const [modalError, setModalError] = useState<string | null>(null);
  const [savingModal, setSavingModal] = useState(false);
  const [testingModal, setTestingModal] = useState(false);

  // Email HTML Preview Modal
  const [previewModal, setPreviewModal] = useState<{ subject: string; html: string } | null>(null);
  const [previewBusy, setPreviewBusy] = useState(false);

  const severityOptions = useMemo(
    () => [
      { value: 'Info', label: 'Info' },
      { value: 'Warning', label: 'Warning' },
      { value: 'Critical', label: 'Critical' },
    ],
    []
  );

  const methodOptions = useMemo(
    () => [
      { value: 'POST', label: 'POST' },
      { value: 'PUT', label: 'PUT' },
      { value: 'PATCH', label: 'PATCH' },
    ],
    []
  );

  const authOptions = useMemo(
    () => [
      { value: 'None', label: t('AuthNone') },
      { value: 'Bearer', label: t('AuthBearer') },
      { value: 'Basic', label: t('AuthBasic') },
      { value: 'ApiKeyHeader', label: t('AuthApiKey') },
    ],
    [t]
  );

  const applyBundle = useCallback((bundle: NotificationBundleResponse) => {
    setChannels(bundle.channels ?? []);
    const cd = typeof bundle.defaultCooldownMinutes === 'number' ? bundle.defaultCooldownMinutes : 15;
    setDefaultCooldownMinutes(cd);
    setCooldownDraft(String(cd));
    setDeliveries(bundle.recentDeliveries ?? []);
  }, []);

  const load = useCallback(
    async (signal?: AbortSignal) => {
      setLoading((prev) => prev || (channels.length === 0 && deliveries.length === 0));
      try {
        const [bundleRes, servicesRes] = await Promise.all([
          apiGet<NotificationBundleResponse>('/api/alerts/notifications', undefined, signal),
          apiGet<{ services: string[] }>('/api/services', undefined, signal).catch(() => ({ services: [] })),
        ]);
        applyBundle(bundleRes);
        setAvailableServices(servicesRes.services ?? []);
        setError(null);
      } catch (err) {
        if (!signal?.aborted && !isAbortError(err)) {
          setError(formatApiError(err, 'Failed to load notification channels'));
        }
      } finally {
        if (!signal?.aborted) setLoading(false);
      }
    },
    [applyBundle]
  );

  useEffect(() => {
    const ctrl = new AbortController();
    void load(ctrl.signal);
    return () => ctrl.abort();
  }, [load]);

  const handleSaveGlobalCooldown = async () => {
    const parsed = Math.max(0, Math.min(10080, Math.round(Number(cooldownDraft) || 0)));
    setSavingCooldown(true);
    try {
      const res = await apiMutate<NotificationBundleResponse>('PUT', '/api/alerts/notifications/settings', {
        defaultCooldownMinutes: parsed,
      });
      applyBundle(res);
      onNotify(t('CooldownSavedMsg'), 'ok');
    } catch (err) {
      onNotify(formatApiError(err, 'Failed to save cooldown'), 'error');
    } finally {
      setSavingCooldown(false);
    }
  };

  const openAddModal = (initialType: NotificationChannelType = 'Email') => {
    setEditingId(null);
    setDraft(createDraftChannel(initialType));
    setUseCustomCooldown(false);
    setCustomCooldownStr(String(defaultCooldownMinutes));
    setHeadersList([]);
    setCustomServiceInput('');
    setShowSecret(false);
    setModalError(null);
    setModalOpen(true);
  };

  const openEditModal = (ch: NotificationChannelDto) => {
    setEditingId(ch.id);
    const cloned: NotificationChannelDto = {
      ...ch,
      serviceFilter: [...(ch.serviceFilter ?? [])],
      email: ch.type === 'Email' ? { ...createEmptyEmail(), ...(ch.email ?? {}) } : null,
      webhook: ch.type === 'Webhook' ? { ...createEmptyWebhook(), ...(ch.webhook ?? {}) } : null,
      telegram: ch.type === 'Telegram' ? { ...createEmptyTelegram(), ...(ch.telegram ?? {}) } : null,
    };
    setDraft(cloned);
    setUseCustomCooldown(ch.cooldownMinutes !== null && ch.cooldownMinutes !== undefined);
    setCustomCooldownStr(
      ch.cooldownMinutes !== null && ch.cooldownMinutes !== undefined
        ? String(ch.cooldownMinutes)
        : String(defaultCooldownMinutes)
    );
    const customHdrs = cloned.webhook?.customHeaders ?? {};
    setHeadersList(Object.entries(customHdrs).map(([key, value]) => ({ key, value })));
    setCustomServiceInput('');
    setShowSecret(false);
    setModalError(null);
    setModalOpen(true);
  };

  const switchDraftType = (nextType: NotificationChannelType) => {
    if (editingId) return;
    setDraft((prev) => ({
      ...prev,
      type: nextType,
      email: nextType === 'Email' ? prev.email ?? createEmptyEmail() : null,
      webhook: nextType === 'Webhook' ? prev.webhook ?? createEmptyWebhook() : null,
      telegram: nextType === 'Telegram' ? prev.telegram ?? createEmptyTelegram() : null,
    }));
    setShowSecret(false);
    setModalError(null);
  };

  const buildDraftPayload = (): NotificationChannelDto => {
    const customHeaders: Record<string, string> = {};
    for (const pair of headersList) {
      const k = pair.key.trim();
      if (k) customHeaders[k] = pair.value;
    }

    const cooldownVal = useCustomCooldown
      ? Math.max(0, Math.min(10080, Math.round(Number(customCooldownStr) || 0)))
      : null;

    return {
      ...draft,
      id: editingId ?? draft.id,
      name: draft.name.trim(),
      cooldownMinutes: cooldownVal,
      email: draft.type === 'Email' ? draft.email ?? createEmptyEmail() : null,
      webhook:
        draft.type === 'Webhook'
          ? { ...(draft.webhook ?? createEmptyWebhook()), customHeaders }
          : null,
      telegram: draft.type === 'Telegram' ? draft.telegram ?? createEmptyTelegram() : null,
    };
  };

  const handleSaveModal = async (e: React.FormEvent) => {
    e.preventDefault();
    if (savingModal) return;
    setModalError(null);

    const payload = buildDraftPayload();
    setSavingModal(true);
    try {
      const url = editingId
        ? `/api/alerts/notifications/channels/${encodeURIComponent(editingId)}`
        : '/api/alerts/notifications/channels';
      const res = await apiMutate<NotificationBundleResponse>(editingId ? 'PUT' : 'POST', url, payload);
      applyBundle(res);
      setModalOpen(false);
      onNotify(editingId ? t('ChannelUpdatedMsg') : t('ChannelCreatedMsg'), 'ok');
    } catch (err) {
      setModalError(formatApiError(err, 'Failed to save channel'));
    } finally {
      setSavingModal(false);
    }
  };

  const handleQuickToggle = async (ch: NotificationChannelDto, enabled: boolean) => {
    if (togglingId) return;
    setTogglingId(ch.id);
    try {
      const res = await apiMutate<NotificationBundleResponse>(
        'PUT',
        `/api/alerts/notifications/channels/${encodeURIComponent(ch.id)}`,
        { ...ch, enabled }
      );
      applyBundle(res);
      onNotify(enabled ? t('ChannelEnabled') : t('Disabled'), 'info');
    } catch (err) {
      onNotify(formatApiError(err, 'Failed to update channel'), 'error');
    } finally {
      setTogglingId(null);
    }
  };

  const handleSendTestById = async (ch: NotificationChannelDto) => {
    if (testingId) return;
    setTestingId(ch.id);
    try {
      const res = await apiMutate<{
        result: NotificationDeliveryDto;
        recentDeliveries: NotificationDeliveryDto[];
      }>('POST', '/api/alerts/notifications/test', { channelId: ch.id });
      setDeliveries(res.recentDeliveries ?? []);
      if (res.result.success) {
        onNotify(`${t('TestDeliveryOk')} (${formatDuration(res.result.durationMs)})`, 'ok');
      } else {
        onNotify(`${t('TestDeliveryFailed')}: ${res.result.errorMessage || 'Unknown error'}`, 'error');
      }
    } catch (err) {
      onNotify(formatApiError(err, t('TestDeliveryFailed')), 'error');
    } finally {
      setTestingId(null);
    }
  };

  const handleTestModalDraft = async () => {
    if (testingModal) return;
    setTestingModal(true);
    setModalError(null);
    try {
      const payload = buildDraftPayload();
      const res = await apiMutate<{
        result: NotificationDeliveryDto;
        recentDeliveries: NotificationDeliveryDto[];
      }>('POST', '/api/alerts/notifications/test', {
        channelId: editingId || undefined,
        channelConfig: payload,
      });
      setDeliveries(res.recentDeliveries ?? []);
      if (res.result.success) {
        onNotify(`${t('TestDeliveryOk')} (${formatDuration(res.result.durationMs)})`, 'ok');
      } else {
        setModalError(res.result.errorMessage || t('TestDeliveryFailed'));
        onNotify(`${t('TestDeliveryFailed')}: ${res.result.errorMessage || ''}`, 'error');
      }
    } catch (err) {
      const msg = formatApiError(err, t('TestDeliveryFailed'));
      setModalError(msg);
      onNotify(msg, 'error');
    } finally {
      setTestingModal(false);
    }
  };

  const handleConfirmDelete = async () => {
    if (!deleteTarget) return;
    const target = deleteTarget;
    setDeleteTarget(null);
    try {
      const res = await apiMutate<NotificationBundleResponse>(
        'DELETE',
        `/api/alerts/notifications/channels/${encodeURIComponent(target.id)}`
      );
      applyBundle(res);
      onNotify(t('ChannelDeletedMsg'), 'info');
    } catch (err) {
      onNotify(formatApiError(err, 'Delete failed'), 'error');
    }
  };

  const handlePreviewEmail = async (emailConfig?: EmailNotificationConfigDto | null) => {
    if (previewBusy) return;
    setPreviewBusy(true);
    try {
      const res = await apiMutate<{ subject: string; html: string }>(
        'POST',
        '/api/alerts/notifications/preview-email',
        emailConfig ?? createEmptyEmail()
      );
      setPreviewModal(res);
    } catch (err) {
      onNotify(formatApiError(err, 'Failed to render email preview'), 'error');
    } finally {
      setPreviewBusy(false);
    }
  };

  const toggleServiceInFilter = (svc: string) => {
    setDraft((prev) => {
      const exists = prev.serviceFilter.some((s) => s.toLowerCase() === svc.toLowerCase());
      return {
        ...prev,
        serviceFilter: exists
          ? prev.serviceFilter.filter((s) => s.toLowerCase() !== svc.toLowerCase())
          : [...prev.serviceFilter, svc],
      };
    });
  };

  const addCustomServiceToFilter = () => {
    const trimmed = customServiceInput.trim();
    if (!trimmed) return;
    if (!draft.serviceFilter.some((s) => s.toLowerCase() === trimmed.toLowerCase())) {
      setDraft((prev) => ({ ...prev, serviceFilter: [...prev.serviceFilter, trimmed] }));
    }
    setCustomServiceInput('');
  };

  const mergedServiceChoices = useMemo(() => {
    const set = new Set<string>(availableServices);
    draft.serviceFilter.forEach((s) => set.add(s));
    return Array.from(set).sort((a, b) => a.localeCompare(b));
  }, [availableServices, draft.serviceFilter]);

  const activeCount = channels.filter((c) => c.enabled).length;
  const cooldownDirty = Number(cooldownDraft) !== defaultCooldownMinutes;

  if (error && channels.length === 0) {
    return (
      <div className="rl-panel">
        <ErrorState error={error} onRetry={() => void load()} />
      </div>
    );
  }

  if (loading && channels.length === 0) {
    return (
      <div className="rl-panel">
        <LoadingState />
      </div>
    );
  }

  return (
    <div className="space-y-4">
      {/* Clean Header Bar: Summary + Global Repeat Cooldown + Add Channel */}
      <div className="rl-panel p-4 flex flex-wrap items-center justify-between gap-3">
        <div className="min-w-0">
          <div className="flex flex-wrap items-center gap-2">
            <h3 className="text-sm font-semibold text-ink-primary">{t('NotificationChannelsTab')}</h3>
            <Badge tone={activeCount > 0 ? 'ok' : 'neutral'}>
              {activeCount} / {channels.length} {t('ChannelEnabled')}
            </Badge>
          </div>
          <p className="mt-0.5 text-[11px] text-ink-muted">{t('NotificationsSubtitle')}</p>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          {/* Global Repeat Cooldown (Anti-Spam) Control */}
          <div
            className="flex items-center gap-1.5 rounded-xl border border-borderc-subtle bg-surface-2/80 px-2.5 py-1"
            title={t('RepeatCooldownHint')}
          >
            <Clock className="h-3.5 w-3.5 text-brand shrink-0" />
            <span className="text-[11px] font-medium text-ink-secondary whitespace-nowrap">
              {t('RepeatCooldownLabel')}:
            </span>
            <input
              type="number"
              min={0}
              max={10080}
              value={cooldownDraft}
              onChange={(e) => setCooldownDraft(e.target.value)}
              className="w-16 rounded-md border border-borderc-subtle bg-surface-1 px-2 py-0.5 text-xs font-mono font-semibold text-ink-primary tabular-nums focus:border-brand focus:outline-none"
              aria-label={t('RepeatCooldownLabel')}
            />
            <span className="text-[11px] text-ink-muted">{t('MinutesUnitShort')}</span>
            {cooldownDirty && (
              <button
                type="button"
                disabled={savingCooldown}
                onClick={handleSaveGlobalCooldown}
                className="ms-1 inline-flex items-center gap-1 rounded-md bg-brand px-2 py-0.5 text-[11px] font-semibold text-white hover:opacity-90 disabled:opacity-50"
              >
                {savingCooldown ? (
                  <Loader2 className="h-3 w-3 animate-spin" />
                ) : (
                  <Save className="h-3 w-3" />
                )}
                {t('Save')}
              </button>
            )}
          </div>

          <button
            type="button"
            className="rl-btn h-8 w-8 px-0"
            onClick={() => void load()}
            title={t('Refresh')}
          >
            <RefreshCw className="h-3.5 w-3.5" />
          </button>

          <button
            type="button"
            className="rl-btn-primary h-8 px-3 text-xs"
            onClick={() => openAddModal('Email')}
          >
            <Plus className="h-3.5 w-3.5" />
            {t('AddChannelBtn')}
          </button>
        </div>
      </div>

      {/* Configured Notification Channels List */}
      <div className="rl-panel overflow-hidden">
        {channels.length === 0 ? (
          <div className="p-8 text-center space-y-4">
            <div className="mx-auto flex h-12 w-12 items-center justify-center rounded-2xl border border-borderc-subtle bg-surface-2 text-brand">
              <BellRing className="h-5 w-5" />
            </div>
            <div className="space-y-1">
              <div className="text-sm font-semibold text-ink-primary">{t('NoChannelsConfigured')}</div>
              <p className="mx-auto max-w-md text-xs text-ink-muted">{t('NoChannelsConfiguredDesc')}</p>
            </div>
            <div className="flex flex-wrap items-center justify-center gap-2 pt-1">
              <button
                type="button"
                className="rl-btn h-8 px-3 text-xs"
                onClick={() => openAddModal('Email')}
              >
                <Mail className="h-3.5 w-3.5 text-blue-500" />
                {t('AddEmailChannel')}
              </button>
              <button
                type="button"
                className="rl-btn h-8 px-3 text-xs"
                onClick={() => openAddModal('Webhook')}
              >
                <Globe className="h-3.5 w-3.5 text-violet-500" />
                {t('AddWebhookChannel')}
              </button>
              <button
                type="button"
                className="rl-btn h-8 px-3 text-xs"
                onClick={() => openAddModal('Telegram')}
              >
                <Send className="h-3.5 w-3.5 text-cyan-500" />
                {t('AddTelegramChannel')}
              </button>
            </div>
          </div>
        ) : (
          <div className="divide-y divide-borderc-subtle">
            {channels.map((ch) => {
              const { Icon, boxCls, badgeCls } = channelVisual(ch.type);
              const effectiveCd =
                ch.cooldownMinutes !== null && ch.cooldownMinutes !== undefined
                  ? ch.cooldownMinutes
                  : defaultCooldownMinutes;
              const isCustomCd = ch.cooldownMinutes !== null && ch.cooldownMinutes !== undefined;

              return (
                <div
                  key={ch.id}
                  className={`flex flex-wrap items-center justify-between gap-3 px-4 py-3.5 transition-colors hover:bg-surface-2/40 ${!ch.enabled ? 'opacity-70' : ''
                    }`}
                >
                  {/* Channel Identity & Metadata */}
                  <div className="flex items-start gap-3 min-w-0 flex-1">
                    <div
                      className={`mt-0.5 flex h-9 w-9 shrink-0 items-center justify-center rounded-xl border ${boxCls}`}
                    >
                      <Icon className="h-4 w-4" />
                    </div>
                    <div className="min-w-0 flex-1 space-y-1">
                      <div className="flex flex-wrap items-center gap-2">
                        <span className="truncate text-xs font-semibold text-ink-primary">
                          {ch.name || ch.type}
                        </span>
                        <span
                          className={`inline-flex items-center rounded-md border px-1.5 py-0.5 text-[10px] font-bold uppercase tracking-wider ${badgeCls}`}
                        >
                          {ch.type}
                        </span>
                        <Badge tone={severityTone(ch.minimumSeverity)}>
                          ≥ {ch.minimumSeverity}
                        </Badge>
                        <span className="inline-flex items-center gap-1 rounded-md border border-borderc-subtle bg-surface-2 px-1.5 py-0.5 text-[10px] font-medium text-ink-secondary tabular-nums">
                          <Clock className="h-2.5 w-2.5 text-ink-muted" />
                          {effectiveCd > 0
                            ? `${effectiveCd} ${t('MinutesUnitShort')}${isCustomCd ? '' : ` (${t('DefaultLabel')})`}`
                            : t('NoCooldownLabel')}
                        </span>
                        {ch.serviceFilter && ch.serviceFilter.length > 0 && (
                          <span
                            className="inline-flex items-center gap-1 rounded-md border border-brand/25 bg-brand-soft px-1.5 py-0.5 text-[10px] font-medium text-brand"
                            title={ch.serviceFilter.join(', ')}
                          >
                            <Boxes className="h-2.5 w-2.5" />
                            {ch.serviceFilter.length === 1
                              ? ch.serviceFilter[0]
                              : `${ch.serviceFilter.length} ${t('ServicesCountLabel')}`}
                          </span>
                        )}
                      </div>
                      <div className="truncate font-mono text-[11px] text-ink-muted">
                        {ch.targetSummary || '—'}
                      </div>
                    </div>
                  </div>

                  {/* Quick Actions */}
                  <div className="flex flex-wrap items-center gap-1.5">
                    {ch.type === 'Email' && (
                      <button
                        type="button"
                        className="rl-btn h-7 px-2 text-[11px]"
                        onClick={() => void handlePreviewEmail(ch.email)}
                        disabled={previewBusy}
                        title={t('PreviewEmailTemplate')}
                      >
                        <FileCode2 className="h-3 w-3" />
                        <span className="hidden md:inline">{t('PreviewEmailShort')}</span>
                      </button>
                    )}

                    <button
                      type="button"
                      className="rl-btn h-7 px-2.5 text-[11px]"
                      onClick={() => void handleSendTestById(ch)}
                      disabled={testingId !== null}
                      title={t('SendTest')}
                    >
                      {testingId === ch.id ? (
                        <Loader2 className="h-3 w-3 animate-spin" />
                      ) : (
                        <Send className="h-3 w-3" />
                      )}
                      {testingId === ch.id ? t('SendingTest') : t('SendTest')}
                    </button>

                    <button
                      type="button"
                      className="rl-btn h-7 px-2.5 text-[11px]"
                      onClick={() => openEditModal(ch)}
                    >
                      <Edit3 className="h-3 w-3" />
                      {t('Edit')}
                    </button>

                    <button
                      type="button"
                      className="rl-btn-danger h-7 w-7 px-0"
                      onClick={() => setDeleteTarget(ch)}
                      title={t('Delete')}
                      aria-label={t('Delete')}
                    >
                      <Trash2 className="h-3.5 w-3.5" />
                    </button>

                    <div className="ms-1">
                      <SwitchToggle
                        checked={ch.enabled}
                        disabled={togglingId === ch.id}
                        label={ch.name || ch.type}
                        onChange={(next) => void handleQuickToggle(ch, next)}
                      />
                    </div>
                  </div>
                </div>
              );
            })}
          </div>
        )}
      </div>

      {/* Recent Delivery Log */}
      <div className="rl-panel overflow-hidden">
        <div className="rl-panel-header">
          <div className="text-xs font-semibold text-ink-primary">{t('DeliveryLogTitle')}</div>
          <span className="text-[11px] text-ink-muted tabular-nums">{deliveries.length}</span>
        </div>
        {deliveries.length === 0 ? (
          <EmptyState icon={<Send className="h-4 w-4" />} title={t('NoDeliveriesYet')} />
        ) : (
          <div className="overflow-x-auto">
            <table className="rl-table">
              <thead>
                <tr>
                  <th>{t('ColDate')}</th>
                  <th>{t('ColChannel')}</th>
                  <th>{t('ColTarget')}</th>
                  <th>{t('ColRule')}</th>
                  <th>{t('ColStatus')}</th>
                  <th className="text-end">{t('ColDuration')}</th>
                </tr>
              </thead>
              <tbody>
                {deliveries.map((d) => (
                  <tr key={d.id}>
                    <td className="font-mono text-[11px] text-ink-secondary tabular-nums whitespace-nowrap">
                      {formatTimestamp(d.timestampUtc)}
                    </td>
                    <td className="whitespace-nowrap">
                      <div className="flex items-center gap-1.5">
                        <span className="text-xs font-semibold text-ink-primary">
                          {d.channelName || d.channel}
                        </span>
                        <Badge tone="neutral">{d.channel}</Badge>
                        {d.isTest && <Badge tone="info">TEST</Badge>}
                      </div>
                    </td>
                    <td
                      className="max-w-[200px] truncate font-mono text-[11px] text-ink-secondary"
                      title={d.target}
                    >
                      {d.target || '—'}
                    </td>
                    <td className="max-w-[180px] truncate text-xs text-ink-primary" title={d.ruleName}>
                      {d.ruleName}
                    </td>
                    <td>
                      <div className="flex items-center gap-1.5">
                        <Badge tone={d.success ? 'ok' : 'error'}>
                          {d.success ? (
                            <CheckCircle2 className="h-3 w-3" />
                          ) : (
                            <XCircle className="h-3 w-3" />
                          )}
                          {d.success ? t('DeliverySent') : t('DeliveryFailed')}
                          {d.statusCode ? ` (${d.statusCode})` : ''}
                        </Badge>
                        {!d.success && d.errorMessage && (
                          <span
                            className="max-w-[220px] truncate text-[11px] text-rose-600 dark:text-rose-400"
                            title={d.errorMessage}
                          >
                            {d.errorMessage}
                          </span>
                        )}
                      </div>
                    </td>
                    <td className="text-end font-mono text-[11px] text-ink-muted tabular-nums whitespace-nowrap">
                      {formatDuration(d.durationMs)}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>

      {/* ADD / EDIT CHANNEL RIGHT SLIDE-OVER DRAWER */}
      <SlideOverDrawer
        open={modalOpen}
        onClose={() => setModalOpen(false)}
        closeDisabled={savingModal}
        size="lg"
        icon={<BellRing className="h-4 w-4" />}
        title={editingId ? t('EditChannelTitle') : t('AddChannelTitle')}
        subtitle={t('NotificationsSubtitle')}
        footer={
          <div className="flex flex-wrap items-center justify-between gap-2">
            <button
              type="button"
              className="rl-btn h-8 px-3 text-xs"
              disabled={testingModal || savingModal}
              onClick={() => void handleTestModalDraft()}
            >
              {testingModal ? (
                <Loader2 className="h-3.5 w-3.5 animate-spin" />
              ) : (
                <Send className="h-3.5 w-3.5" />
              )}
              {testingModal ? t('SendingTest') : t('SendTest')}
            </button>
            <div className="flex items-center gap-2">
              <button
                type="button"
                className="rl-btn h-8 px-3 text-xs"
                disabled={savingModal}
                onClick={() => setModalOpen(false)}
              >
                {t('Cancel')}
              </button>
              <button
                type="submit"
                form="rl-channel-drawer-form"
                className="rl-btn-primary h-8 px-4 text-xs"
                disabled={savingModal}
              >
                {savingModal ? (
                  <Loader2 className="h-3.5 w-3.5 animate-spin" />
                ) : (
                  <Save className="h-3.5 w-3.5" />
                )}
                {t('Save')}
              </button>
            </div>
          </div>
        }
      >
        <form id="rl-channel-drawer-form" onSubmit={handleSaveModal} className="space-y-4 text-xs">
                {modalError && (
                  <div className="rounded-lg border border-rose-500/35 bg-rose-500/10 px-3 py-2 text-xs text-rose-700 dark:text-rose-300">
                    {modalError}
                  </div>
                )}

                {/* Channel Type Selector Cards */}
                <div>
                  <label className="mb-1.5 block text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
                    {t('ChannelTypeLabel')}
                  </label>
                  <div className="grid grid-cols-3 gap-2.5">
                    {(
                      [
                        { type: 'Email' as const, title: t('EmailChannelTitle'), Icon: Mail },
                        { type: 'Webhook' as const, title: t('WebhookChannelTitle'), Icon: Globe },
                        { type: 'Telegram' as const, title: t('TelegramChannelTitle'), Icon: Send },
                      ]
                    ).map(({ type, title, Icon }) => {
                      const selected = draft.type === type;
                      return (
                        <button
                          key={type}
                          type="button"
                          disabled={Boolean(editingId)}
                          onClick={() => switchDraftType(type)}
                          className={`flex flex-col items-start gap-1 rounded-xl border p-3 text-start transition-all disabled:cursor-default ${selected
                              ? 'border-brand bg-brand-soft text-brand shadow-sm'
                              : editingId
                                ? 'border-borderc-subtle bg-surface-2/40 text-ink-muted opacity-50'
                                : 'border-borderc-subtle bg-surface-2/60 text-ink-secondary hover:border-borderc-strong hover:bg-surface-2'
                            }`}
                        >
                          <Icon className="h-4 w-4" />
                          <span className="text-xs font-semibold leading-tight">{title}</span>
                        </button>
                      );
                    })}
                  </div>
                </div>

                {/* Common Channel Fields */}
                <div className="grid grid-cols-1 gap-3 sm:grid-cols-3">
                  <div className="sm:col-span-2">
                    <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                      {t('ChannelNameLabel')}
                    </label>
                    <input
                      type="text"
                      className="rl-input w-full"
                      placeholder={
                        draft.type === 'Email'
                          ? 'SRE On-Call Email'
                          : draft.type === 'Webhook'
                            ? 'Production Slack / Teams'
                            : 'Ops Telegram Alerts'
                      }
                      value={draft.name}
                      onChange={(e) => setDraft((d) => ({ ...d, name: e.target.value }))}
                      required
                    />
                  </div>

                  <div>
                    <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                      {t('MinSeverity')}
                    </label>
                    <SelectDropdown
                      size="md"
                      searchable={false}
                      value={draft.minimumSeverity}
                      options={severityOptions}
                      onChange={(v) =>
                        setDraft((d) => ({
                          ...d,
                          minimumSeverity: v as 'Info' | 'Warning' | 'Critical',
                        }))
                      }
                      className="w-full"
                    />
                  </div>
                </div>

                {/* Per-Channel Cooldown Override & Enabled Toggle */}
                <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                  <div className="rounded-xl border border-borderc-subtle bg-surface-2/50 p-3 space-y-2">
                    <div className="flex items-center justify-between gap-2">
                      <span className="text-[11px] font-semibold text-ink-primary">
                        {t('ChannelCooldownLabel')}
                      </span>
                      <button
                        type="button"
                        onClick={() => setUseCustomCooldown((v) => !v)}
                        className="text-[11px] font-medium text-brand hover:underline"
                      >
                        {useCustomCooldown
                          ? `${t('UseGlobalDefault')} (${defaultCooldownMinutes} ${t('MinutesUnitShort')})`
                          : t('OverrideCooldown')}
                      </button>
                    </div>
                    {useCustomCooldown ? (
                      <div className="flex items-center gap-2">
                        <input
                          type="number"
                          min={0}
                          max={10080}
                          className="rl-input h-8 w-24 font-mono tabular-nums"
                          value={customCooldownStr}
                          onChange={(e) => setCustomCooldownStr(e.target.value)}
                        />
                        <span className="text-[11px] text-ink-muted">
                          {t('MinutesUnitShort')} (0 = {t('NoCooldownLabel')})
                        </span>
                      </div>
                    ) : (
                      <p className="text-[11px] text-ink-muted">
                        {t('InheritsGlobalCooldown')} ({defaultCooldownMinutes} {t('MinutesUnitShort')})
                      </p>
                    )}
                  </div>

                  <div className="flex items-center justify-between rounded-xl border border-borderc-subtle bg-surface-2/50 p-3">
                    <div>
                      <div className="text-[11px] font-semibold text-ink-primary">{t('ChannelEnabled')}</div>
                      <div className="text-[10px] text-ink-muted">{t('ChannelEnabledHint')}</div>
                    </div>
                    <SwitchToggle
                      checked={draft.enabled}
                      label={t('ChannelEnabled')}
                      onChange={(enabled) => setDraft((d) => ({ ...d, enabled }))}
                    />
                  </div>
                </div>

                {/* Optional Service Filter */}
                <div className="rounded-xl border border-borderc-subtle bg-surface-2/40 p-3 space-y-2">
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <span className="text-[11px] font-semibold text-ink-primary">
                      {t('ChannelServiceFilterLabel')}
                    </span>
                    <span className="text-[10px] text-ink-muted">
                      {draft.serviceFilter.length === 0
                        ? t('AllServices')
                        : `${draft.serviceFilter.length} ${t('ServicesCountLabel')}`}
                    </span>
                  </div>
                  <div className="flex flex-wrap gap-1.5">
                    {mergedServiceChoices.map((svc) => {
                      const active = draft.serviceFilter.some((s) => s.toLowerCase() === svc.toLowerCase());
                      return (
                        <button
                          key={svc}
                          type="button"
                          onClick={() => toggleServiceInFilter(svc)}
                          className={`inline-flex items-center gap-1 rounded-md border px-2 py-0.5 font-mono text-[11px] transition-colors ${active
                              ? 'border-brand bg-brand-soft font-semibold text-brand'
                              : 'border-borderc-subtle bg-surface-1 text-ink-secondary hover:border-borderc-strong'
                            }`}
                        >
                          {svc}
                        </button>
                      );
                    })}
                  </div>
                  <div className="flex items-center gap-2">
                    <input
                      type="text"
                      className="rl-input h-7 flex-1 font-mono text-[11px]"
                      placeholder={t('AddServiceNamePlaceholder')}
                      value={customServiceInput}
                      onChange={(e) => setCustomServiceInput(e.target.value)}
                      onKeyDown={(e) => {
                        if (e.key === 'Enter') {
                          e.preventDefault();
                          addCustomServiceToFilter();
                        }
                      }}
                    />
                    <button
                      type="button"
                      className="rl-btn h-7 px-2.5 text-[11px]"
                      onClick={addCustomServiceToFilter}
                    >
                      <Plus className="h-3 w-3" /> {t('Add')}
                    </button>
                  </div>
                </div>

                {/* TYPE-SPECIFIC FIELDS: EMAIL (SMTP) */}
                {draft.type === 'Email' && draft.email && (
                  <div className="space-y-3 border-t border-borderc-subtle pt-3">
                    <div className="flex items-center justify-between gap-2">
                      <span className="text-[11px] font-semibold uppercase tracking-wider text-ink-muted">
                        SMTP
                      </span>
                      <button
                        type="button"
                        className="rl-btn h-7 px-2.5 text-[11px]"
                        disabled={previewBusy}
                        onClick={() => void handlePreviewEmail(draft.email)}
                      >
                        <FileCode2 className="h-3 w-3" />
                        {t('PreviewEmailTemplate')}
                      </button>
                    </div>

                    <div className="grid grid-cols-1 gap-3 sm:grid-cols-3">
                      <div className="sm:col-span-2">
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('SmtpHost')}
                        </label>
                        <input
                          type="text"
                          className="rl-input w-full"
                          placeholder="smtp.office365.com"
                          value={draft.email.host}
                          onChange={(e) =>
                            setDraft((d) => ({ ...d, email: { ...d.email!, host: e.target.value } }))
                          }
                        />
                      </div>
                      <div>
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('SmtpPort')}
                        </label>
                        <input
                          type="number"
                          min={1}
                          max={65535}
                          className="rl-input w-full tabular-nums"
                          value={draft.email.port}
                          onChange={(e) =>
                            setDraft((d) => ({
                              ...d,
                              email: { ...d.email!, port: Number(e.target.value) || 587 },
                            }))
                          }
                        />
                      </div>

                      <div>
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('SmtpUsername')}
                        </label>
                        <input
                          type="text"
                          className="rl-input w-full"
                          placeholder="alerts@company.com"
                          value={draft.email.username}
                          onChange={(e) =>
                            setDraft((d) => ({ ...d, email: { ...d.email!, username: e.target.value } }))
                          }
                        />
                      </div>

                      <div className="sm:col-span-2">
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('SmtpPassword')}
                        </label>
                        <div className="relative flex items-center">
                          <input
                            type={showSecret ? 'text' : 'password'}
                            className="rl-input w-full pe-8"
                            placeholder={draft.email.hasPassword ? t('SecretSavedHint') : '••••••••'}
                            value={draft.email.password}
                            onChange={(e) =>
                              setDraft((d) => ({ ...d, email: { ...d.email!, password: e.target.value } }))
                            }
                          />
                          <button
                            type="button"
                            tabIndex={-1}
                            onClick={() => setShowSecret((v) => !v)}
                            className="absolute end-2 text-ink-muted hover:text-ink-primary"
                          >
                            {showSecret ? <EyeOff className="h-3.5 w-3.5" /> : <Eye className="h-3.5 w-3.5" />}
                          </button>
                        </div>
                      </div>

                      <div>
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('FromAddress')}
                        </label>
                        <input
                          type="email"
                          className="rl-input w-full"
                          placeholder="alerts@company.com"
                          value={draft.email.fromAddress}
                          onChange={(e) =>
                            setDraft((d) => ({
                              ...d,
                              email: { ...d.email!, fromAddress: e.target.value },
                            }))
                          }
                        />
                      </div>

                      <div>
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('FromName')}
                        </label>
                        <input
                          type="text"
                          className="rl-input w-full"
                          placeholder="RuntimeLens Alerts"
                          value={draft.email.fromName}
                          onChange={(e) =>
                            setDraft((d) => ({ ...d, email: { ...d.email!, fromName: e.target.value } }))
                          }
                        />
                      </div>

                      <div>
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('SubjectPrefix')}
                        </label>
                        <input
                          type="text"
                          className="rl-input w-full"
                          placeholder="[RuntimeLens]"
                          value={draft.email.subjectPrefix}
                          onChange={(e) =>
                            setDraft((d) => ({
                              ...d,
                              email: { ...d.email!, subjectPrefix: e.target.value },
                            }))
                          }
                        />
                      </div>

                      <div className="sm:col-span-2">
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('RecipientsLabel')}
                        </label>
                        <input
                          type="text"
                          className="rl-input w-full"
                          placeholder="oncall@company.com, sre@company.com"
                          value={draft.email.recipients}
                          onChange={(e) =>
                            setDraft((d) => ({
                              ...d,
                              email: { ...d.email!, recipients: e.target.value },
                            }))
                          }
                        />
                        <p className="mt-1 text-[10px] text-ink-muted">{t('RecipientsHint')}</p>
                      </div>

                      <div>
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('DashboardUrlLabel')}
                        </label>
                        <input
                          type="url"
                          className="rl-input w-full"
                          placeholder="https://obs.internal/runtimelens"
                          value={draft.email.dashboardBaseUrl}
                          onChange={(e) =>
                            setDraft((d) => ({
                              ...d,
                              email: { ...d.email!, dashboardBaseUrl: e.target.value },
                            }))
                          }
                        />
                      </div>
                    </div>

                    <div className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-borderc-subtle bg-surface-2/60 px-3 py-2">
                      <div>
                        <span className="text-xs font-medium text-ink-primary">{t('UseSslTls')}</span>
                        <div className="text-[10px] text-ink-muted">{t('SmtpStartTlsHint')}</div>
                      </div>
                      <SwitchToggle
                        checked={draft.email.useSsl}
                        label={t('UseSslTls')}
                        onChange={(useSsl) =>
                          setDraft((d) => ({ ...d, email: { ...d.email!, useSsl } }))
                        }
                      />
                    </div>
                  </div>
                )}

                {/* TYPE-SPECIFIC FIELDS: WEBHOOK / API */}
                {draft.type === 'Webhook' && draft.webhook && (
                  <div className="space-y-3 border-t border-borderc-subtle pt-3">
                    <div className="grid grid-cols-1 gap-3 sm:grid-cols-4">
                      <div className="sm:col-span-3">
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('EndpointUrl')}
                        </label>
                        <input
                          type="url"
                          className="rl-input w-full font-mono"
                          placeholder="https://hooks.slack.com/services/..."
                          value={draft.webhook.url}
                          onChange={(e) =>
                            setDraft((d) => ({ ...d, webhook: { ...d.webhook!, url: e.target.value } }))
                          }
                        />
                      </div>
                      <div>
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('HttpMethodLabel')}
                        </label>
                        <SelectDropdown
                          size="md"
                          searchable={false}
                          value={draft.webhook.httpMethod}
                          options={methodOptions}
                          onChange={(v) =>
                            setDraft((d) => ({
                              ...d,
                              webhook: { ...d.webhook!, httpMethod: v as 'POST' | 'PUT' | 'PATCH' },
                            }))
                          }
                          className="w-full"
                        />
                      </div>

                      <div className="sm:col-span-2">
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('AuthTypeLabel')}
                        </label>
                        <SelectDropdown
                          size="md"
                          searchable={false}
                          value={draft.webhook.authType}
                          options={authOptions}
                          onChange={(v) =>
                            setDraft((d) => ({
                              ...d,
                              webhook: {
                                ...d.webhook!,
                                authType: v as 'None' | 'Bearer' | 'Basic' | 'ApiKeyHeader',
                              },
                            }))
                          }
                          className="w-full"
                        />
                      </div>

                      <div>
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('TimeoutSec')}
                        </label>
                        <input
                          type="number"
                          min={2}
                          max={30}
                          className="rl-input w-full tabular-nums"
                          value={draft.webhook.timeoutSeconds}
                          onChange={(e) =>
                            setDraft((d) => ({
                              ...d,
                              webhook: { ...d.webhook!, timeoutSeconds: Number(e.target.value) || 10 },
                            }))
                          }
                        />
                      </div>

                      {draft.webhook.authType === 'ApiKeyHeader' && (
                        <div>
                          <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                            {t('AuthHeaderName')}
                          </label>
                          <input
                            type="text"
                            className="rl-input w-full font-mono"
                            placeholder="X-API-Key"
                            value={draft.webhook.authHeaderName}
                            onChange={(e) =>
                              setDraft((d) => ({
                                ...d,
                                webhook: { ...d.webhook!, authHeaderName: e.target.value },
                              }))
                            }
                          />
                        </div>
                      )}

                      {draft.webhook.authType !== 'None' && (
                        <div className="sm:col-span-4">
                          <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                            {t('AuthTokenLabel')}
                          </label>
                          <div className="relative flex items-center">
                            <input
                              type={showSecret ? 'text' : 'password'}
                              className="rl-input w-full pe-8 font-mono"
                              placeholder={draft.webhook.hasAuthToken ? t('SecretSavedHint') : '••••••••'}
                              value={draft.webhook.authToken}
                              onChange={(e) =>
                                setDraft((d) => ({
                                  ...d,
                                  webhook: { ...d.webhook!, authToken: e.target.value },
                                }))
                              }
                            />
                            <button
                              type="button"
                              tabIndex={-1}
                              onClick={() => setShowSecret((v) => !v)}
                              className="absolute end-2 text-ink-muted hover:text-ink-primary"
                            >
                              {showSecret ? <EyeOff className="h-3.5 w-3.5" /> : <Eye className="h-3.5 w-3.5" />}
                            </button>
                          </div>
                        </div>
                      )}
                    </div>

                    {/* Custom Headers */}
                    <div className="space-y-1.5">
                      <div className="flex items-center justify-between">
                        <label className="text-[11px] font-medium text-ink-muted">
                          {t('CustomHeadersLabel')}
                        </label>
                        <button
                          type="button"
                          className="rl-btn h-6 px-2 text-[11px]"
                          onClick={() => setHeadersList((prev) => [...prev, { key: '', value: '' }])}
                        >
                          <Plus className="h-3 w-3" /> {t('AddHeader')}
                        </button>
                      </div>
                      {headersList.map((pair, idx) => (
                        <div key={idx} className="flex items-center gap-2">
                          <input
                            type="text"
                            className="rl-input flex-1 font-mono"
                            placeholder="X-Custom-Header"
                            value={pair.key}
                            onChange={(e) =>
                              setHeadersList((prev) =>
                                prev.map((item, i) => (i === idx ? { ...item, key: e.target.value } : item))
                              )
                            }
                          />
                          <input
                            type="text"
                            className="rl-input flex-1 font-mono"
                            placeholder="value"
                            value={pair.value}
                            onChange={(e) =>
                              setHeadersList((prev) =>
                                prev.map((item, i) =>
                                  i === idx ? { ...item, value: e.target.value } : item
                                )
                              )
                            }
                          />
                          <button
                            type="button"
                            className="rl-btn-danger h-8 w-8 px-0"
                            onClick={() => setHeadersList((prev) => prev.filter((_, i) => i !== idx))}
                          >
                            <Trash2 className="h-3.5 w-3.5" />
                          </button>
                        </div>
                      ))}
                    </div>

                    {/* Payload Template + 1-Click Official Presets */}
                    <div className="space-y-1.5">
                      <div className="flex flex-wrap items-center justify-between gap-2">
                        <label className="text-[11px] font-medium text-ink-muted">
                          {t('PayloadTemplateLabel')}
                        </label>
                        <div className="flex flex-wrap items-center gap-1">
                          <span className="inline-flex items-center gap-1 text-[10px] text-ink-muted me-1">
                            <Sparkles className="h-3 w-3 text-brand" />
                            {t('WebhookPresetsLabel')}:
                          </span>
                          {(
                            [
                              { label: 'Default JSON', value: '' },
                              { label: 'Slack', value: SLACK_WEBHOOK_TEMPLATE },
                              { label: 'MS Teams', value: TEAMS_WORKFLOWS_TEMPLATE },
                              { label: 'Discord', value: DISCORD_WEBHOOK_TEMPLATE },
                            ] as const
                          ).map((preset) => (
                            <button
                              key={preset.label}
                              type="button"
                              onClick={() =>
                                setDraft((d) => ({
                                  ...d,
                                  webhook: { ...d.webhook!, customPayloadTemplate: preset.value },
                                }))
                              }
                              className="rounded-md border border-borderc-subtle bg-surface-2 px-2 py-0.5 text-[10px] font-medium text-ink-secondary hover:border-brand hover:text-brand transition-colors"
                            >
                              {preset.label}
                            </button>
                          ))}
                        </div>
                      </div>
                      <textarea
                        rows={4}
                        className="w-full rounded-lg border border-borderc-subtle bg-surface-2 p-2.5 font-mono text-[11px] text-ink-primary placeholder:text-ink-muted focus:border-brand focus:outline-none focus:ring-2 focus:ring-brand/20"
                        placeholder='{"text": "[{{severity}}] {{ruleName}}: {{message}} ({{serviceName}})"}'
                        value={draft.webhook.customPayloadTemplate}
                        onChange={(e) =>
                          setDraft((d) => ({
                            ...d,
                            webhook: { ...d.webhook!, customPayloadTemplate: e.target.value },
                          }))
                        }
                      />
                      <p className="text-[10px] text-ink-muted">{t('PayloadTemplateHint')}</p>
                    </div>
                  </div>
                )}

                {/* TYPE-SPECIFIC FIELDS: TELEGRAM BOT */}
                {draft.type === 'Telegram' && draft.telegram && (
                  <div className="space-y-3 border-t border-borderc-subtle pt-3">
                    <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                      <div className="sm:col-span-2">
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('BotTokenLabel')}
                        </label>
                        <div className="relative flex items-center">
                          <input
                            type={showSecret ? 'text' : 'password'}
                            className="rl-input w-full pe-8 font-mono"
                            placeholder={draft.telegram.hasBotToken ? t('SecretSavedHint') : '123456789:AAH...'}
                            value={draft.telegram.botToken}
                            onChange={(e) =>
                              setDraft((d) => ({
                                ...d,
                                telegram: { ...d.telegram!, botToken: e.target.value },
                              }))
                            }
                          />
                          <button
                            type="button"
                            tabIndex={-1}
                            onClick={() => setShowSecret((v) => !v)}
                            className="absolute end-2 text-ink-muted hover:text-ink-primary"
                          >
                            {showSecret ? <EyeOff className="h-3.5 w-3.5" /> : <Eye className="h-3.5 w-3.5" />}
                          </button>
                        </div>
                        <p className="mt-1 text-[10px] text-ink-muted">{t('BotTokenHint')}</p>
                      </div>

                      <div>
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('ChatIdLabel')}
                        </label>
                        <input
                          type="text"
                          className="rl-input w-full font-mono"
                          placeholder="-1001234567890"
                          value={draft.telegram.chatId}
                          onChange={(e) =>
                            setDraft((d) => ({
                              ...d,
                              telegram: { ...d.telegram!, chatId: e.target.value },
                            }))
                          }
                        />
                        <p className="mt-1 text-[10px] text-ink-muted">{t('ChatIdHint')}</p>
                      </div>

                      <div>
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('ThreadIdLabel')}
                        </label>
                        <input
                          type="number"
                          min={0}
                          className="rl-input w-full font-mono tabular-nums"
                          placeholder="Optional"
                          value={draft.telegram.messageThreadId ?? ''}
                          onChange={(e) =>
                            setDraft((d) => ({
                              ...d,
                              telegram: {
                                ...d.telegram!,
                                messageThreadId: e.target.value ? Number(e.target.value) : null,
                              },
                            }))
                          }
                        />
                      </div>

                      <div className="sm:col-span-2">
                        <label className="mb-1 block text-[11px] font-medium text-ink-muted">
                          {t('DashboardUrlLabel')}
                        </label>
                        <input
                          type="url"
                          className="rl-input w-full"
                          placeholder="https://obs.internal/runtimelens"
                          value={draft.telegram.dashboardBaseUrl}
                          onChange={(e) =>
                            setDraft((d) => ({
                              ...d,
                              telegram: { ...d.telegram!, dashboardBaseUrl: e.target.value },
                            }))
                          }
                        />
                      </div>
                    </div>

                    <div className="flex items-center justify-between rounded-lg border border-borderc-subtle bg-surface-2/60 px-3 py-2">
                      <span className="text-xs font-medium text-ink-secondary">
                        {t('SilentNotification')}
                      </span>
                      <SwitchToggle
                        checked={draft.telegram.disableNotification}
                        label={t('SilentNotification')}
                        onChange={(disableNotification) =>
                          setDraft((d) => ({
                            ...d,
                            telegram: { ...d.telegram!, disableNotification },
                          }))
                        }
                      />
                    </div>

                    <div className="flex items-start gap-2 rounded-lg border border-cyan-500/25 bg-cyan-500/5 px-3 py-2 text-[11px] text-ink-secondary">
                      <Info className="h-3.5 w-3.5 shrink-0 text-cyan-500 mt-0.5" />
                      <span>{t('TelegramApiComplianceHint')}</span>
                    </div>
                  </div>
                )}
        </form>
      </SlideOverDrawer>

      {/* EMAIL TEMPLATE PREVIEW MODAL */}
      {previewModal && (
        <div className="fixed inset-0 z-[80] flex items-center justify-center p-4">
          <div
            className="fixed inset-0 bg-black/70 backdrop-blur-sm"
            onClick={() => setPreviewModal(null)}
          />
          <div className="rl-popover-in relative z-10 flex max-h-[90vh] w-full max-w-3xl flex-col overflow-hidden rounded-2xl border border-borderc-strong bg-surface-1 shadow-elevated">
            <div className="flex items-center justify-between gap-2 border-b border-borderc-subtle px-4 py-3">
              <div className="min-w-0">
                <div className="text-xs font-semibold text-ink-primary">{t('EmailPreviewTitle')}</div>
                <div className="truncate font-mono text-[11px] text-ink-muted">
                  {previewModal.subject}
                </div>
              </div>
              <button
                type="button"
                onClick={() => setPreviewModal(null)}
                className="rounded-lg p-1 text-ink-muted hover:bg-surface-2 hover:text-ink-primary"
                aria-label={t('Close')}
              >
                <X className="h-4 w-4" />
              </button>
            </div>
            <iframe
              title="Email Template Preview"
              sandbox=""
              srcDoc={previewModal.html}
              className="h-[72vh] w-full bg-[#f1f5f9]"
            />
          </div>
        </div>
      )}

      {/* DELETE CHANNEL CONFIRM MODAL */}
      <ConfirmModal
        open={Boolean(deleteTarget)}
        title={t('DeleteChannelTitle')}
        message={deleteTarget ? `${deleteTarget.name} (${deleteTarget.type}) — ${t('DeleteChannelConfirm')}` : ''}
        confirmLabel={t('Delete')}
        cancelLabel={t('Cancel')}
        danger
        onConfirm={handleConfirmDelete}
        onCancel={() => setDeleteTarget(null)}
      />
    </div>
  );
};
