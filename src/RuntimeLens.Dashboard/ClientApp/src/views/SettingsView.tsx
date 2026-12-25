import React from 'react';
import { Check, Database, Gauge, Info, Minus, Send, Shield, Trash2 } from 'lucide-react';
import type { SettingsResponse } from '../types';
import { Badge, MeterBar, Panel, QueryView } from '../components/UiPrimitives';
import { hasRolePermission, isRestrictedToServices } from '../lib/config';
import { formatBytes, formatNumber, formatPercent, formatRelativeTime, formatUptime } from '../lib/format';
import { type Translate, usePrefs } from '../lib/i18n';
import { useQuery } from '../lib/useQuery';

type Row = [label: string, value: React.ReactNode];

const Rows: React.FC<{ rows: Row[] }> = ({ rows }) => (
  <dl className="px-4 py-1.5">
    {rows.map(([label, value]) => (
      <div key={label} className="flex items-center justify-between gap-4 border-b border-borderc-subtle py-2.5 text-xs last:border-b-0">
        <dt className="text-ink-secondary">{label}</dt>
        <dd className="min-w-0 text-end font-medium break-words text-ink-primary tabular-nums">{value}</dd>
      </div>
    ))}
  </dl>
);

const Flag: React.FC<{ on: boolean; label?: string }> = ({ on, label }) => {
  const { t } = usePrefs();
  return (
    <Badge tone={on ? 'ok' : 'neutral'}>
      {on ? <Check className="h-3 w-3" aria-hidden /> : <Minus className="h-3 w-3" aria-hidden />}
      {label ?? t(on ? 'Enabled' : 'Disabled')}
    </Badge>
  );
};

const formatDays = (days: number, t: Translate): string => (days > 0 ? formatUptime(days * 86_400) : t('Unlimited'));

export const SettingsView: React.FC<{ refreshKey: number; onClear: () => void }> = ({ refreshKey, onClear }) => {
  const { t } = usePrefs();
  const query = useQuery<SettingsResponse>('/api/settings', undefined, refreshKey);

  return (
    <QueryView query={query}>
      {({ pipeline, storage, retention, security, masking, features, publicDashboards, collector, ...app }) => {
        const usedBytes = storage.estimatedSizeBytes ?? 0;
        const diskShare = retention.maxDiskBytes > 0 ? (usedBytes / retention.maxDiskBytes) * 100 : 0;
        const queueShare = pipeline.queueCapacity > 0 ? (pipeline.stats.currentQueueDepth / pipeline.queueCapacity) * 100 : 0;
        const keepsByTime = retention.enforceTimeRetention !== false;
        const period = (days: number) => (keepsByTime ? formatDays(days, t) : t('Unlimited'));
        const authentication = security.userManagementEnabled ? t('AuthUserAccounts') : security.basicAuthEnabled ? t('AuthBasicSingle') : security.authorizationPolicyConfigured || security.rbacConfigured ? t('AuthPolicyRbac') : t('AnonymousDev');
        return (
          <div>
            <div className="gap-4 *:mb-4 *:break-inside-avoid lg:gap-5 lg:*:mb-5 xl:columns-2 3xl:columns-3 4xl:columns-4">
              <Panel title={t('Application')} icon={<Info className="h-4 w-4" />}>
                <Rows
                  rows={[
                    [t('LabelService'), app.serviceName],
                    [t('LabelEnvironment'), app.environment || '—'],
                    [t('LabelInstance'), <span className="font-mono">{app.instanceId}</span>],
                    [t('Version'), app.version],
                    [t('Sampling'), formatPercent(app.sampling.rate * 100)],
                  ]}
                />
                <div className="flex flex-wrap gap-1.5 border-t border-borderc-subtle p-4">
                  {Object.entries(features).map(([name, enabled]) => (
                    <Flag key={name} on={enabled} label={t(`Feature_${name}`, name)} />
                  ))}
                </div>
              </Panel>

              <Panel title={t('PipelineHealth')} subtitle={t('PipelineHint')} icon={<Gauge className="h-4 w-4" />}>
                <div className="px-4 pt-3.5">
                  <div className="mb-1.5 flex justify-between text-xs">
                    <span className="text-ink-secondary">{t('QueueDepth')}</span>
                    <span className="font-medium tabular-nums">
                      {formatNumber(pipeline.stats.currentQueueDepth)} / {formatNumber(pipeline.queueCapacity)}
                    </span>
                  </div>
                  <MeterBar percent={queueShare} color={queueShare >= 90 ? 'var(--status-crit)' : queueShare >= 70 ? 'var(--status-warn)' : undefined} />
                </div>
                <Rows
                  rows={[
                    [t('Processed'), formatNumber(pipeline.stats.processedCount)],
                    [t('Dropped'), pipeline.stats.droppedCount > 0 ? <span className="text-warn-ink">{formatNumber(pipeline.stats.droppedCount)}</span> : '0'],
                    [t('FailedWrites'), pipeline.stats.failedCount > 0 ? <span className="text-crit-ink">{formatNumber(pipeline.stats.failedCount)}</span> : '0'],
                    [t('BatchSize'), formatNumber(pipeline.batchSize)],
                    [t('FlushInterval'), `${formatNumber(pipeline.flushIntervalMs)} ms`],
                    [t('DropPolicy'), t(`DropPolicy_${pipeline.dropPolicy}`, pipeline.dropPolicy)],
                    [t('LastFlush'), formatRelativeTime(pipeline.stats.lastFlushUtc)],
                  ]}
                />
              </Panel>

              <Panel title={t('StorageAndRetention')} icon={<Database className="h-4 w-4" />} actions={<Badge tone="info">{storage.providerName}</Badge>}>
                {retention.maxDiskBytes > 0 && (
                  <div className="px-4 pt-3.5">
                    <div className="mb-1.5 flex justify-between text-xs">
                      <span className="text-ink-secondary">{t('DiskUtilization')}</span>
                      <span className="font-medium tabular-nums">
                        {formatBytes(usedBytes)} / {formatBytes(retention.maxDiskBytes)}
                      </span>
                    </div>
                    <MeterBar percent={diskShare} color={diskShare >= 95 ? 'var(--status-crit)' : diskShare >= 85 ? 'var(--status-warn)' : undefined} />
                  </div>
                )}
                <Rows
                  rows={[
                    [t('StoredTraces'), `${formatNumber(storage.traceCount)} · ${period(retention.tracesDays)}`],
                    [t('StoredLogs'), `${formatNumber(storage.logCount)} · ${period(retention.logsDays)}`],
                    [t('StoredMetrics'), `${formatNumber(storage.metricCount)} · ${period(retention.metricsDays)}`],
                    [t('StoredAlerts'), `${formatNumber(storage.alertCount)} · ${period(retention.alertsDays)}`],
                    ...(retention.maxDiskBytes > 0 ? [] : [[t('DiskSize'), formatBytes(usedBytes)] as Row]),
                    ...((storage.partitionCount ?? 1) > 1 ? [[t('PartitionsLabel'), formatNumber(storage.partitionCount)] as Row] : []),
                  ]}
                />
              </Panel>

              <Panel title={t('SecurityPosture')} icon={<Shield className="h-4 w-4" />}>
                <Rows
                  rows={[
                    [t('AuthTypeLabel'), authentication],
                    [t('AuthenticatedUser'), security.authenticatedUser || '—'],
                    [t('CsrfGuard'), <Flag on={security.csrfProtectionEnabled} />],
                    [t('RateLimit'), t('RequestsPerMinute', { count: formatNumber(security.rateLimitPerMinute) })],
                    [t('PublicDashboards'), <Flag on={publicDashboards?.enabled ?? false} />],
                    [t('MaskingRules'), <Flag on={masking.enabled} />],
                    ...(masking.enabled
                      ? ([
                          [t('MaskSqlParameters'), <Flag on={masking.maskSqlParameters} />],
                          [t('MaskConnectionStrings'), <Flag on={masking.maskConnectionStrings} />],
                          [t('MaskCreditCards'), <Flag on={masking.maskCreditCards} />],
                          [t('MaskEmails'), <Flag on={masking.maskEmails} />],
                          [t('SensitiveKeysLabel'), formatNumber(masking.sensitiveKeysCount)],
                        ] as Row[])
                      : []),
                  ]}
                />
              </Panel>

              {collector && (
                <Panel title={t('CollectorTitle')} subtitle={t('CollectorHint')} icon={<Send className="h-4 w-4" />} actions={<Badge tone={collector.lastError ? 'warn' : 'ok'}>{t(collector.lastError ? 'CollectorRetrying' : 'CollectorOk')}</Badge>}>
                  <Rows
                    rows={[
                      [t('CollectorSent'), formatNumber(collector.sentBatches)],
                      [t('CollectorQueued'), formatNumber(collector.queuedBatches)],
                      [t('CollectorDropped'), formatNumber(collector.droppedBatches)],
                      [t('CollectorLastSuccess'), formatRelativeTime(collector.lastSuccessUtc)],
                      ...(collector.lastError ? [[t('CollectorLastError'), <span className="font-mono text-2xs">{collector.lastError}</span>] as Row] : []),
                    ]}
                  />
                </Panel>
              )}

              {hasRolePermission('Admin') && !isRestrictedToServices() && (
                <section className="rl-panel flex flex-wrap items-center justify-between gap-3 border-crit/35! p-4">
                  <div className="min-w-0 flex-1 basis-64">
                    <h2 className="text-[0.8125rem] font-semibold text-crit-ink">{t('DangerZone')}</h2>
                    <p className="mt-0.5 text-xs text-ink-secondary">{t('ClearHint')}</p>
                  </div>
                  <button type="button" className="rl-btn-danger" onClick={onClear}>
                    <Trash2 className="h-3.5 w-3.5" />
                    {t('ClearAll')}
                  </button>
                </section>
              )}
            </div>
          </div>
        );
      }}
    </QueryView>
  );
};
