import React, { useEffect, useMemo, useState } from 'react';
import {
  AlertTriangle,
  Bell,
  Check,
  CheckCircle2,
  Database,
  Lock,
  Shield,
  Sliders,
  Trash2,
} from 'lucide-react';
import type {
  AlertsBundle,
  ExceptionsResponse,
  GlobalFilterState,
  SettingsResponse,
} from '../types';
import {
  apiGet,
  apiMutate,
  formatApiError,
  formatBytes,
  formatCompact,
  formatTimestamp,
  globalFilterParams,
  hasRolePermission,
  isAbortError,
} from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { EChart, useChartPalette } from '../components/EChart';
import { Badge, EmptyState, ErrorState, LoadingState, severityTone } from '../components/UiPrimitives';
import { NotificationChannelsPanel } from '../components/NotificationChannelsPanel';

export const ExceptionsView: React.FC<{
  filters: GlobalFilterState;
  refreshTick: number;
  onInspectTrace: (traceId: string) => void;
}> = ({ filters, refreshTick, onInspectTrace }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const [data, setData] = useState<ExceptionsResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [retrySeq, setRetrySeq] = useState(0);
  const [expandedIdx, setExpandedIdx] = useState<number | null>(null);

  useEffect(() => {
    const ctrl = new AbortController();
    setLoading((prev) => prev || !data);
    apiGet<ExceptionsResponse>('/api/exceptions', globalFilterParams(filters), ctrl.signal)
      .then((res) => {
        setData(res);
        setError(null);
      })
      .catch((err) => {
        if (!ctrl.signal.aborted && !isAbortError(err)) {
          setError(formatApiError(err, 'Failed to load exceptions'));
        }
      })
      .finally(() => {
        if (!ctrl.signal.aborted) setLoading(false);
      });
    return () => ctrl.abort();
  }, [filters, refreshTick, retrySeq]);

  const freqOption = useMemo(() => {
    const groups = [...(data?.groups ?? [])].slice(0, 8).reverse();
    return {
      tooltip: {
        trigger: 'axis',
        axisPointer: { type: 'shadow' },
        backgroundColor: palette.tooltipBg,
        borderColor: palette.tooltipBorder,
        textStyle: { color: palette.tooltipText, fontSize: 12 },
      },
      grid: { top: 10, right: 24, bottom: 20, left: 10, containLabel: true },
      xAxis: {
        type: 'value',
        axisLabel: { color: palette.muted, fontSize: 10 },
        splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
      },
      yAxis: {
        type: 'category',
        data: groups.map((g) => g.exceptionType),
        axisLabel: { color: palette.text, fontSize: 11, fontFamily: 'monospace' },
      },
      series: [
        {
          type: 'bar',
          barMaxWidth: 18,
          itemStyle: { color: palette.rose, borderRadius: [0, 5, 5, 0] },
          data: groups.map((g) => g.count),
        },
      ],
    };
  }, [data, palette]);

  if (error && !data) {
    return (
      <div className="rl-panel">
        <ErrorState error={error} onRetry={() => setRetrySeq((n) => n + 1)} />
      </div>
    );
  }

  if (loading && !data) {
    return (
      <div className="rl-panel">
        <LoadingState />
      </div>
    );
  }

  return (
    <div className="space-y-4">
      {(data?.groups?.length ?? 0) > 0 && (
        <div className="rl-panel">
          <div className="rl-panel-header">
            <h2 className="text-xs font-semibold">
              {t('ExceptionGroups')} ({data?.totalExceptions ?? 0})
            </h2>
          </div>
          <div className="p-3">
            <EChart option={freqOption} height={210} />
          </div>
        </div>
      )}

      <div className="grid grid-cols-1 lg:grid-cols-2 gap-3.5">
        {(data?.groups ?? []).map((g) => (
          <div key={g.exceptionType} className="rl-panel flex h-full flex-col justify-between gap-3 p-4">
            <div className="space-y-2">
              <div className="flex items-start justify-between gap-2">
                <div className="font-mono text-xs font-bold text-rose-600 dark:text-rose-400 break-all">{g.exceptionType}</div>
                <Badge tone="error">{g.count}×</Badge>
              </div>
              <div className="text-xs text-ink-primary break-words">{g.latestMessage}</div>
            </div>
            <div className="flex items-center justify-between gap-2 border-t border-borderc-subtle pt-2.5 text-[11px] text-ink-muted">
              <span className="min-w-0 flex-1 truncate font-mono" title={g.affectedEndpoints.join(', ')}>
                {g.affectedEndpoints.join(', ')}
              </span>
              <button
                type="button"
                className="rl-btn h-7 px-2.5 text-[11px] shrink-0"
                onClick={() => onInspectTrace(g.latestTraceId)}
              >
                {t('ViewTrace')}
              </button>
            </div>
          </div>
        ))}
      </div>

      <div className="rl-panel overflow-hidden">
        <div className="rl-panel-header">
          <h2 className="text-xs font-semibold">{t('RecentOccurrences')}</h2>
        </div>
        {(data?.occurrences?.length ?? 0) > 0 ? (
          <div className="divide-y divide-borderc-subtle">
            {data!.occurrences.map((occ, idx) => (
              <div key={`${occ.traceId}-${idx}`} className="p-3.5 space-y-2">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div className="flex items-center gap-2 min-w-0">
                    <Badge tone="error">{occ.type}</Badge>
                    <span className="font-mono text-xs truncate text-ink-primary">{occ.endpoint || occ.operationName}</span>
                  </div>
                  <div className="flex items-center gap-2">
                    <span className="font-mono text-[11px] text-ink-muted">{formatTimestamp(occ.timestampUtc)}</span>
                    <button type="button" className="rl-btn h-7 text-[11px]" onClick={() => onInspectTrace(occ.traceId)}>
                      {t('ViewTrace')}
                    </button>
                    {occ.stackTrace && (
                      <button
                        type="button"
                        className="rl-btn h-7 text-[11px]"
                        onClick={() => setExpandedIdx(expandedIdx === idx ? null : idx)}
                      >
                        {t('StackTrace')}
                      </button>
                    )}
                  </div>
                </div>
                <div className="text-xs text-ink-secondary">{occ.message}</div>
                {expandedIdx === idx && occ.stackTrace && (
                  <pre className="max-h-56 overflow-auto rounded-lg border border-rose-200 dark:border-rose-500/25 bg-rose-50 dark:bg-surface-0 p-3 font-mono text-[11px] text-rose-900 dark:text-rose-200 whitespace-pre">
                    {occ.stackTrace}
                  </pre>
                )}
              </div>
            ))}
          </div>
        ) : (
          <EmptyState icon={<AlertTriangle className="h-5 w-5" />} title={t('HealthyThresholds')} />
        )}
      </div>
    </div>
  );
};

export const AlertsView: React.FC<{
  filters?: GlobalFilterState;
  refreshTick: number;
  onInspectTrace: (traceId: string) => void;
  onNotify: (msg: string, tone?: 'ok' | 'error' | 'info') => void;
  onAlertsChanged: () => void;
}> = ({ filters, refreshTick, onInspectTrace, onNotify, onAlertsChanged }) => {
  const { t } = usePrefs();
  const [bundle, setBundle] = useState<AlertsBundle | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [tab, setTab] = useState<'active' | 'history' | 'rules' | 'notifications'>('active');

  const load = (signal?: AbortSignal) => {
    setLoading((prev) => prev || !bundle);
    const params: Record<string, string | number | boolean> = { includeHistory: true };
    if (filters?.service) params.service = filters.service;
    apiGet<AlertsBundle>('/api/alerts', params, signal)
      .then((res) => {
        setBundle(res);
        setError(null);
      })
      .catch((err) => {
        if (!signal?.aborted && !isAbortError(err)) {
          setError(formatApiError(err, 'Failed to load alerts'));
        }
      })
      .finally(() => {
        if (!signal?.aborted) setLoading(false);
      });
  };

  useEffect(() => {
    const ctrl = new AbortController();
    load(ctrl.signal);
    return () => ctrl.abort();
  }, [refreshTick, filters?.service]);

  const acknowledge = async (id: string) => {
    try {
      await apiMutate('POST', `/api/alerts/${encodeURIComponent(id)}/acknowledge`);
      onNotify(t('Acknowledged'), 'ok');
      load();
      onAlertsChanged();
    } catch (e) {
      onNotify(e instanceof Error ? e.message : 'Acknowledge failed', 'error');
    }
  };

  const clearAlerts = async () => {
    try {
      await apiMutate('POST', '/api/alerts/clear');
      onNotify(t('ClearedMsg'), 'info');
      load();
      onAlertsChanged();
    } catch (e) {
      onNotify(e instanceof Error ? e.message : 'Clear failed', 'error');
    }
  };

  const list = tab === 'active' ? bundle?.active ?? [] : bundle?.history ?? [];

  return (
    <div className="space-y-4">
      <div className="rl-panel p-3 flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-1.5">
          {[
            { id: 'active' as const, label: `${t('ActiveAlertsTab')} (${bundle?.active.length ?? 0})` },
            { id: 'history' as const, label: `${t('AlertHistoryTab')} (${bundle?.history.length ?? 0})` },
            { id: 'rules' as const, label: `${t('AlertRulesTab')} (${bundle?.rules.length ?? 0})` },
            ...(hasRolePermission('Admin')
              ? [{ id: 'notifications' as const, label: t('NotificationChannelsTab') }]
              : []),
          ].map((tb) => (
            <button
              key={tb.id}
              type="button"
              onClick={() => setTab(tb.id)}
              className={`rounded-lg px-3 py-1.5 text-xs font-medium transition-all ${tab === tb.id
                ? 'bg-brand text-white'
                : 'bg-surface-2 text-ink-secondary hover:text-ink-primary'
                }`}
            >
              {tb.label}
            </button>
          ))}
        </div>
        {hasRolePermission('Admin') && tab !== 'notifications' && (
          <button type="button" className="rl-btn-danger" onClick={clearAlerts}>
            <Trash2 className="h-3.5 w-3.5" /> {t('ClearAlerts')}
          </button>
        )}
      </div>

      {tab === 'notifications' && hasRolePermission('Admin') ? (
        <NotificationChannelsPanel onNotify={onNotify} />
      ) : tab !== 'rules' ? (
        <div className="rl-panel overflow-hidden">
          {error && !bundle ? (
            <ErrorState error={error} onRetry={() => load()} />
          ) : loading && !bundle ? (
            <LoadingState />
          ) : list.length > 0 ? (
            <div className="divide-y divide-borderc-subtle">
              {list.map((al) => (
                <div key={al.id} className="flex flex-wrap items-center justify-between gap-3 p-4">
                  <div className="space-y-1 min-w-0 flex-1">
                    <div className="flex flex-wrap items-center gap-2">
                      <Badge tone={severityTone(al.severity)}>{al.severity}</Badge>
                      <Badge tone={al.state === 'Resolved' ? 'ok' : al.state === 'Acknowledged' ? 'info' : 'warn'}>
                        {al.state}
                      </Badge>
                      <span className="text-xs font-semibold text-ink-primary">{al.ruleName}</span>
                    </div>
                    <div className="text-xs text-ink-secondary">{al.message}</div>
                    <div className="font-mono text-[11px] text-ink-muted">
                      {formatTimestamp(al.timestampUtc)}
                      {al.acknowledgedBy ? ` · ${t('AcknowledgedBy')} ${al.acknowledgedBy}` : ''}
                    </div>
                  </div>
                  <div className="flex items-center gap-2 shrink-0">
                    {al.traceId && (
                      <button type="button" className="rl-btn h-7" onClick={() => onInspectTrace(al.traceId!)}>
                        {t('ViewTrace')}
                      </button>
                    )}
                    {al.state === 'Firing' && hasRolePermission('Operator') && (
                      <button type="button" className="rl-btn-primary h-7" onClick={() => acknowledge(al.id)}>
                        <Check className="h-3.5 w-3.5" /> {t('Acknowledge')}
                      </button>
                    )}
                  </div>
                </div>
              ))}
            </div>
          ) : (
            <EmptyState icon={<Bell className="h-5 w-5" />} title={t('NoAlerts')} />
          )}
        </div>
      ) : (
        <div className="rl-panel overflow-hidden">
          {error && !bundle ? (
            <ErrorState error={error} onRetry={() => load()} />
          ) : loading && !bundle ? (
            <LoadingState />
          ) : (
            <div className="overflow-x-auto">
              <table className="rl-table">
                <thead>
                  <tr>
                    <th>{t('Rule')}</th>
                    <th>{t('Condition')}</th>
                    <th className="text-end">{t('Threshold')}</th>
                    <th>{t('ColSeverity')}</th>
                    <th className="text-end">{t('Cooldown')}</th>
                    <th className="text-end">{t('ColStatus')}</th>
                  </tr>
                </thead>
                <tbody>
                  {(bundle?.rules ?? []).map((r) => (
                    <tr key={r.id}>
                      <td>
                        <div className="font-semibold text-ink-primary">{r.name}</div>
                        <div className="text-[11px] text-ink-muted">{r.description}</div>
                      </td>
                      <td className="font-mono text-xs whitespace-nowrap">{r.conditionType}</td>
                      <td className="text-end font-mono text-xs tabular-nums whitespace-nowrap">
                        {r.operator} {r.threshold}
                      </td>
                      <td>
                        <Badge tone={severityTone(r.severity)}>{r.severity}</Badge>
                      </td>
                      <td className="text-end font-mono text-xs tabular-nums whitespace-nowrap">{r.cooldownSeconds}s</td>
                      <td className="text-end">
                        <Badge tone={r.enabled ? 'ok' : 'neutral'}>
                          {r.enabled ? t('Enabled') : t('Disabled')}
                        </Badge>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>
      )}
    </div>
  );
};

export const SettingsView: React.FC<{
  settings: SettingsResponse | null;
  loading?: boolean;
  error?: string | null;
  onRetry?: () => void;
  onRequestClearAll: () => void;
}> = ({ settings, loading = false, error = null, onRetry, onRequestClearAll }) => {
  const { t } = usePrefs();

  if (error && !settings) {
    return (
      <div className="rl-panel">
        <ErrorState error={error} onRetry={onRetry} />
      </div>
    );
  }

  if (loading && !settings) {
    return (
      <div className="rl-panel">
        <LoadingState />
      </div>
    );
  }

  if (!settings) {
    return (
      <div className="rl-panel">
        <ErrorState error={error} onRetry={onRetry} />
      </div>
    );
  }

  const pStats = settings.pipeline.stats;
  const fillPct =
    settings.pipeline.queueCapacity > 0
      ? Math.min(100, (pStats.currentQueueDepth / settings.pipeline.queueCapacity) * 100)
      : 0;

  return (
    <div className="space-y-4">
      <div className="grid grid-cols-1 lg:grid-cols-2 gap-4">
        {/* Security Posture */}
        <div className="rl-panel flex flex-col overflow-hidden">
          <div className="rl-panel-header">
            <h2 className="text-xs font-semibold flex items-center gap-2">
              <Shield className="h-4 w-4 text-brand" /> {t('SecurityPosture')}
            </h2>
            <Badge tone={settings.security.basicAuthEnabled ? 'ok' : 'neutral'}>
              <Lock className="h-3 w-3" />
              {settings.security.basicAuthEnabled ? t('BasicAuthActive') : t('BasicAuthDisabled')}
            </Badge>
          </div>
          <div className="p-4 grid grid-cols-2 gap-2.5 text-xs flex-1">
            <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
              <div className="text-[10px] text-ink-muted">{t('AuthenticatedUser')}</div>
              <div className="mt-1 font-mono font-semibold truncate">{settings.security.authenticatedUser || t('AnonymousDev')}</div>
            </div>
            <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
              <div className="text-[10px] text-ink-muted">{t('CsrfGuard')}</div>
              <div className="mt-1">
                <Badge tone={settings.security.csrfProtectionEnabled ? 'ok' : 'warn'}>
                  {settings.security.csrfProtectionEnabled ? t('Enforced') : t('Off')}
                </Badge>
              </div>
            </div>
            <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
              <div className="text-[10px] text-ink-muted">{t('AuthPolicyRbac')}</div>
              <div className="mt-1 font-mono font-semibold">
                {settings.security.authorizationPolicyConfigured || settings.security.rbacConfigured
                  ? t('Configured')
                  : t('DefaultLabel')}
              </div>
            </div>
            <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
              <div className="text-[10px] text-ink-muted">{t('RateLimit')}</div>
              <div className="mt-1 font-mono font-semibold tabular-nums">{settings.security.rateLimitPerMinute} req/min</div>
            </div>
          </div>
        </div>

        {/* Pipeline Health */}
        <div className="rl-panel flex flex-col overflow-hidden">
          <div className="rl-panel-header">
            <h2 className="text-xs font-semibold flex items-center gap-2">
              <Sliders className="h-4 w-4 text-emerald-600 dark:text-emerald-400" /> {t('PipelineHealth')}
            </h2>
            <Badge tone="info">{settings.pipeline.dropPolicy}</Badge>
          </div>
          <div className="p-4 space-y-3.5 flex-1 flex flex-col justify-between">
            <div className="space-y-1.5">
              <div className="flex justify-between text-[11px]">
                <span className="text-ink-muted">{t('QueueDepth')}</span>
                <span className="font-mono tabular-nums">
                  {pStats.currentQueueDepth} / {settings.pipeline.queueCapacity}
                </span>
              </div>
              <div className="h-2 rounded-full bg-surface-3 overflow-hidden">
                <div className="h-full rounded-full bg-brand" style={{ width: `${fillPct}%` }} />
              </div>
            </div>
            <div className="grid grid-cols-2 sm:grid-cols-4 gap-2 text-center text-xs">
              <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
                <div className="text-[10px] text-ink-muted">{t('Enqueued')}</div>
                <div className="mt-0.5 font-mono font-bold tabular-nums">{formatCompact(pStats.enqueuedCount)}</div>
              </div>
              <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
                <div className="text-[10px] text-ink-muted">{t('Processed')}</div>
                <div className="mt-0.5 font-mono font-bold tabular-nums text-emerald-600 dark:text-emerald-400">{formatCompact(pStats.processedCount)}</div>
              </div>
              <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
                <div className="text-[10px] text-ink-muted">{t('Dropped')}</div>
                <div className="mt-0.5 font-mono font-bold tabular-nums text-amber-600 dark:text-amber-400">{pStats.droppedCount}</div>
              </div>
              <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
                <div className="text-[10px] text-ink-muted">Batch</div>
                <div className="mt-0.5 font-mono font-bold tabular-nums">{settings.pipeline.batchSize}</div>
              </div>
            </div>
          </div>
        </div>

        {/* Storage & Retention */}
        <div className="rl-panel flex flex-col overflow-hidden">
          <div className="rl-panel-header">
            <h2 className="text-xs font-semibold flex items-center gap-2">
              <Database className="h-4 w-4 text-violet-600 dark:text-violet-400" /> {t('StorageAndRetention')}
            </h2>
            <div className="flex items-center gap-1.5">
              {(settings.storage.partitionCount ?? 1) > 1 && (
                <Badge tone="info">
                  {settings.storage.partitionCount} {t('PartitionsLabel')}
                </Badge>
              )}
              <Badge tone="purple">{settings.storage.providerName}</Badge>
            </div>
          </div>
          <div className="p-4 space-y-3 flex-1">
            {(() => {
              const usedBytes = settings.storage.estimatedSizeBytes ?? settings.storage.approximateDiskBytes ?? 0;
              const maxBytes = settings.retention.maxDiskBytes ?? 0;
              const enforceTime = settings.retention.enforceTimeRetention !== false;
              const timeText = enforceTime
                ? `${Math.round(settings.retention.tracesDays)}d / ${Math.round(settings.retention.logsDays)}d`
                : t('Unlimited');
              const diskText = maxBytes > 0 ? formatBytes(maxBytes) : t('Unlimited');
              const pct = maxBytes > 0 ? Math.min(100, (usedBytes / maxBytes) * 100) : 0;
              const barColor = pct >= 90 ? 'bg-rose-500' : pct >= 75 ? 'bg-amber-500' : 'bg-brand';
              const policySummary =
                enforceTime && maxBytes > 0
                  ? `${Math.round(Math.max(settings.retention.tracesDays, settings.retention.logsDays))}d · ${diskText} (${t('WhicheverFirst')})`
                  : enforceTime
                    ? `${Math.round(Math.max(settings.retention.tracesDays, settings.retention.logsDays))}d`
                    : diskText;

              return (
                <>
                  <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5 space-y-1.5">
                    <div className="flex flex-wrap items-center justify-between gap-2 text-[11px]">
                      <span className="text-ink-muted">{t('RetentionPolicyLabel')}</span>
                      <span className="font-mono font-semibold text-ink-primary">{policySummary}</span>
                    </div>
                    {maxBytes > 0 && (
                      <>
                        <div className="h-2 rounded-full bg-surface-3 overflow-hidden">
                          <div className={`h-full rounded-full transition-all ${barColor}`} style={{ width: `${Math.max(pct > 0 ? 2 : 0, pct)}%` }} />
                        </div>
                        <div className="flex justify-between text-[10px] font-mono text-ink-muted tabular-nums">
                          <span>{t('DiskUtilization')}: {formatBytes(usedBytes)} / {diskText}</span>
                          <span>{pct.toFixed(1)}%</span>
                        </div>
                      </>
                    )}
                  </div>
                  <div className="grid grid-cols-2 sm:grid-cols-3 gap-2.5 text-xs">
                    <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
                      <div className="text-[10px] text-ink-muted">{t('NavTraces')} / {t('Logs')}</div>
                      <div className="mt-1 font-mono font-semibold tabular-nums">
                        {settings.storage.traceCount} / {settings.storage.logCount}
                      </div>
                    </div>
                    <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
                      <div className="text-[10px] text-ink-muted">{t('DiskSize')}</div>
                      <div className="mt-1 font-mono font-semibold tabular-nums">{formatBytes(usedBytes)}</div>
                    </div>
                    <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
                      <div className="text-[10px] text-ink-muted">{t('TracesRetention')} / {t('LogsRetention')}</div>
                      <div className="mt-1 font-mono font-semibold tabular-nums">{timeText}</div>
                    </div>
                    <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
                      <div className="text-[10px] text-ink-muted">{t('MaxDiskCeiling')}</div>
                      <div className="mt-1 font-mono font-semibold tabular-nums">{diskText}</div>
                    </div>
                    <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
                      <div className="text-[10px] text-ink-muted">{t('PartitionsLabel')}</div>
                      <div className="mt-1 font-mono font-semibold tabular-nums">{settings.storage.partitionCount ?? 1}</div>
                    </div>
                    <div className="rounded-lg border border-borderc-subtle bg-surface-2/80 p-2.5">
                      <div className="text-[10px] text-ink-muted">{t('PublicDashboard')}</div>
                      <div className="mt-1">
                        <Badge tone={settings.publicDashboards?.enabled ? 'ok' : 'neutral'}>
                          {settings.publicDashboards?.enabled ? t('Enabled') : t('Disabled')}
                        </Badge>
                      </div>
                    </div>
                  </div>
                </>
              );
            })()}
          </div>
        </div>

        {/* Masking & Feature Flags */}
        <div className="rl-panel flex flex-col overflow-hidden">
          <div className="rl-panel-header">
            <h2 className="text-xs font-semibold flex items-center gap-2">
              <CheckCircle2 className="h-4 w-4 text-cyan-600 dark:text-cyan-400" /> {t('FeatureFlags')} & {t('MaskingRules')}
            </h2>
            <Badge tone={settings.masking.enabled ? 'info' : 'warn'}>
              {t('MaskingRules')}: {settings.masking.enabled ? t('MaskingActive') : t('MaskingOff')}
            </Badge>
          </div>
          <div className="p-4 space-y-3 flex-1 flex flex-col justify-between">
            <div className="flex flex-wrap gap-1.5">
              {Object.entries(settings.features).map(([k, enabled]) => (
                <Badge key={k} tone={enabled ? 'ok' : 'neutral'}>
                  {k}: {enabled ? 'ON' : 'OFF'}
                </Badge>
              ))}
            </div>
            <div className="pt-3 border-t border-borderc-subtle flex flex-wrap gap-1.5">
              <Badge tone="neutral">SQL: {settings.masking.maskSqlParameters ? t('MaskingMasked') : t('MaskingRaw')}</Badge>
              <Badge tone="neutral">ConnStrings: {settings.masking.maskConnectionStrings ? t('MaskingMasked') : t('MaskingRaw')}</Badge>
              <Badge tone="neutral">Cards: {settings.masking.maskCreditCards ? 'Luhn' : t('MaskingOff')}</Badge>
              <Badge tone="neutral">{settings.masking.sensitiveKeysCount} {t('SensitiveKeysLabel')}</Badge>
            </div>
          </div>
        </div>
      </div>

      {/* Danger Zone */}
      {hasRolePermission('Admin') && (
        <div className="rounded-xl border border-rose-500/35 bg-rose-500/[0.06] p-4 flex flex-wrap items-center justify-between gap-3">
          <div>
            <div className="text-xs font-semibold text-rose-700 dark:text-rose-400">{t('DangerZone')}</div>
            <div className="mt-0.5 text-[11px] text-ink-secondary">{t('ClearConfirm')}</div>
          </div>
          <button type="button" className="rl-btn-danger" onClick={onRequestClearAll}>
            <Trash2 className="h-3.5 w-3.5" /> {t('ClearAll')}
          </button>
        </div>
      )}
    </div>
  );
};
