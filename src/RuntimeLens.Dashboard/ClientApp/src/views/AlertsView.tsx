import React, { useState } from 'react';
import { Bell, BellOff, Check, GitBranch, Trash2 } from 'lucide-react';
import type { AlertItem, AlertRuleDefinition, AlertsBundle } from '../types';
import { NotificationChannelsPanel } from '../components/NotificationChannelsPanel';
import { SelectDropdown } from '../components/SelectDropdown';
import { Badge, ConfirmModal, EmptyState, QueryView, Segmented, SeverityBadge } from '../components/UiPrimitives';
import { apiMutate, formatApiError } from '../lib/api';
import { hasRolePermission, isRestrictedToServices } from '../lib/config';
import { formatNumber, formatRelativeTime, formatTimestamp, formatUptime } from '../lib/format';
import { type Translate, usePrefs } from '../lib/i18n';
import { getAlertStateLabel, getConditionUnit, getOperatorSymbol, getRuleName, isBuiltInRule, getSeverityLabel, parseTimeSpan } from '../lib/telemetry';
import { globalFilterParams } from '../lib/timeRange';
import { useQuery } from '../lib/useQuery';
import type { ViewProps } from './viewProps';

type AlertTab = 'active' | 'history' | 'rules' | 'notifications';

const STATES = ['Firing', 'Acknowledged', 'Resolved'];
const ALERT_SEVERITIES = ['Critical', 'Warning', 'Info'];
const HISTORY_LIMIT = 500;

const withUnit = (value: number, unit: string): string => (unit ? `${formatNumber(value, 1)} ${unit}` : formatNumber(value, 2));

export const AlertsView: React.FC<ViewProps> = ({ filters, refreshKey, params, setParams, inspect, notify, refresh }) => {
  const { t } = usePrefs();
  const isAdmin = hasRolePermission('Admin');
  const managesChannels = isAdmin && !isRestrictedToServices();
  const tab = (params.tab as AlertTab) || 'active';
  const [isClearOpen, setIsClearOpen] = useState(false);
  const [pending, setPending] = useState('');
  const query = useQuery<AlertsBundle>('/api/alerts', { ...globalFilterParams(filters), includeHistory: true, severity: params.severity, state: params.state, limit: HISTORY_LIMIT }, refreshKey);

  const run = async (path: string, message: string) => {
    try {
      await apiMutate('POST', path);
      notify(message, 'ok');
      refresh();
    } catch (error) {
      notify(formatApiError(error, t('RequestFailed')), 'error');
    }
  };
  const acknowledge = async (id: string) => {
    setPending(id);
    await run(`/api/alerts/${encodeURIComponent(id)}/acknowledge`, t('Acknowledged'));
    setPending('');
  };

  const data = query.data;
  const active = data?.active ?? [];
  const unitOf = (alert: AlertItem) => {
    const rule = data?.rules.find((r) => r.id === alert.ruleId);
    return rule ? getConditionUnit(rule) : '';
  };

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <Segmented<AlertTab>
          label={t('AlertsTitle')}
          value={tab}
          onChange={(id) => setParams({ tab: id === 'active' ? '' : id })}
          items={[
            { id: 'active', label: t('ActiveAlertsTab'), count: active.length },
            { id: 'history', label: t('AlertHistoryTab') },
            { id: 'rules', label: t('AlertRulesTab'), count: data?.rules.length },
            ...(managesChannels ? [{ id: 'notifications' as const, label: t('NotificationChannelsTab') }] : []),
          ]}
        />
        {tab === 'history' && (
          <div className="flex flex-wrap items-center gap-2">
            <SelectDropdown
              clearable
              activeHighlight
              value={params.severity ?? ''}
              onChange={(severity) => setParams({ severity })}
              options={[{ value: '', label: t('AllSeverities') }, ...ALERT_SEVERITIES.map((s) => ({ value: s, label: getSeverityLabel(s, t) }))]}
              ariaLabel={t('ColSeverity')}
              className="w-44"
            />
            <SelectDropdown
              clearable
              activeHighlight
              value={params.state ?? ''}
              onChange={(state) => setParams({ state })}
              options={[{ value: '', label: t('AllStates') }, ...STATES.map((s) => ({ value: s, label: getAlertStateLabel(s, t) }))]}
              ariaLabel={t('ColStatus')}
              className="w-44"
            />
          </div>
        )}
        {tab === 'active' && isAdmin && active.length > 0 && (
          <button type="button" className="rl-btn-danger" onClick={() => setIsClearOpen(true)}>
            <Trash2 className="h-3.5 w-3.5" />
            {t('ClearAlerts')}
          </button>
        )}
      </div>

      {tab === 'notifications' && isAdmin ? (
        <NotificationChannelsPanel onNotify={notify} />
      ) : (
        <QueryView query={query}>
          {(bundle) =>
            tab === 'rules' ? (
              <RuleTable rules={bundle.rules} />
            ) : (
              <section className={`rl-panel overflow-hidden transition-opacity ${query.isStale ? 'opacity-50' : ''}`}>
                {(tab === 'active' ? bundle.active : bundle.history).length === 0 ? (
                  tab === 'active' ? (
                    <EmptyState icon={<Check className="h-5 w-5" />} title={t('NoAlerts')} />
                  ) : (
                    <EmptyState icon={<BellOff className="h-5 w-5" />} title={t('NoAlertHistory')} />
                  )
                ) : (
                  <ul className="divide-y divide-borderc-subtle">
                    {(tab === 'active' ? bundle.active : bundle.history).map((alert) => (
                      <AlertRow
                        key={alert.id}
                        alert={alert}
                        unit={unitOf(alert)}
                        isPending={pending === alert.id}
                        onInspect={alert.traceId ? () => inspect(alert.traceId as string) : undefined}
                        onAcknowledge={alert.state === 'Firing' && hasRolePermission('Operator') ? () => void acknowledge(alert.id) : undefined}
                      />
                    ))}
                  </ul>
                )}
              </section>
            )
          }
        </QueryView>
      )}

      <ConfirmModal
        open={isClearOpen}
        title={t('ClearAlerts')}
        message={t('ClearAlertsConfirm')}
        confirmLabel={t('ClearAlerts')}
        cancelLabel={t('Cancel')}
        danger
        onConfirm={() => {
          setIsClearOpen(false);
          void run('/api/alerts/clear', t('AlertsClearedMsg'));
        }}
        onCancel={() => setIsClearOpen(false)}
      />
    </div>
  );
};

const AlertRow: React.FC<{ alert: AlertItem; unit: string; isPending: boolean; onInspect?: () => void; onAcknowledge?: () => void }> = ({ alert, unit, isPending, onInspect, onAcknowledge }) => {
  const { t } = usePrefs();
  const hasValues = alert.triggerValue !== undefined && Boolean(alert.thresholdValue);
  // Built-in rules are fully described by operation and values; the stored message says the same in English.
  const isDescribed = hasValues && isBuiltInRule(alert, t);
  return (
    <li className="flex flex-wrap items-start justify-between gap-3 px-4 py-3.5">
      <div className="flex min-w-0 flex-1 basis-72 items-start gap-3">
        <Bell className={`mt-0.5 h-4 w-4 shrink-0 ${alert.state === 'Resolved' ? 'text-ink-muted' : alert.severity === 'Critical' ? 'text-crit-ink' : 'text-warn-ink'}`} aria-hidden />
        <div className="min-w-0">
          <div className="flex flex-wrap items-center gap-2">
            <span className="text-[0.8125rem] font-semibold text-ink-primary">{getRuleName(alert, t)}</span>
            <SeverityBadge severity={alert.severity} />
            <Badge tone={alert.state === 'Resolved' ? 'ok' : alert.state === 'Acknowledged' ? 'info' : 'warn'}>{getAlertStateLabel(alert.state, t)}</Badge>
          </div>
          {hasValues && (
            <div className="mt-1 text-xs break-words text-ink-secondary" title={alert.message}>
              {isDescribed && alert.operationName && (
                <>
                  <span className="font-mono text-ink-primary">{alert.operationName}</span> ·{' '}
                </>
              )}
              {t('AlertValues', { value: withUnit(alert.triggerValue as number, unit), threshold: withUnit(alert.thresholdValue as number, unit) })}
            </div>
          )}
          {!isDescribed && <div className="mt-1 text-xs break-words text-ink-secondary">{alert.message}</div>}
          <div className="mt-1 flex flex-wrap gap-x-2 text-2xs text-ink-muted">
            {[
              alert.serviceName,
              `${formatTimestamp(alert.timestampUtc, false)} (${formatRelativeTime(alert.timestampUtc)})`,
              alert.acknowledgedBy ? t('AcknowledgedByUser', { user: alert.acknowledgedBy }) : '',
              alert.resolvedAtUtc ? t('ResolvedAt', { time: formatTimestamp(alert.resolvedAtUtc, false) }) : '',
            ]
              .filter(Boolean)
              .map((part, index) => (
                <span key={part}>
                  {index > 0 && '· '}
                  {part}
                </span>
              ))}
          </div>
        </div>
      </div>
      <div className="flex shrink-0 items-center gap-2">
        {onInspect && (
          <button type="button" className="rl-btn" onClick={onInspect}>
            <GitBranch className="h-3.5 w-3.5" />
            {t('ViewTrace')}
          </button>
        )}
        {onAcknowledge && (
          <button type="button" className="rl-btn-primary" disabled={isPending} onClick={onAcknowledge}>
            <Check className="h-3.5 w-3.5" />
            {t('Acknowledge')}
          </button>
        )}
      </div>
    </li>
  );
};

function describeCondition(rule: AlertRuleDefinition, t: Translate): string {
  const name = rule.conditionType === 'CustomMetric' && rule.metricName ? rule.metricName : t(`Condition_${rule.conditionType}`, rule.conditionType);
  return `${name} ${getOperatorSymbol(rule.operator)} ${withUnit(rule.threshold, getConditionUnit(rule))}`;
}

const RuleTable: React.FC<{ rules: AlertRuleDefinition[] }> = ({ rules }) => {
  const { t } = usePrefs();
  return (
    <section className="rl-panel overflow-hidden">
      <div className="overflow-x-auto">
        <table className="rl-table">
          <thead>
            <tr>
              <th>{t('Rule')}</th>
              <th>{t('Condition')}</th>
              <th>{t('CriticalFrom')}</th>
              <th className="text-end">{t('ConsecutiveFailures')}</th>
              <th className="text-end">{t('Cooldown')}</th>
              <th>{t('ColSeverity')}</th>
              <th>{t('ColStatus')}</th>
            </tr>
          </thead>
          <tbody>
            {rules.map((rule) => (
              <tr key={rule.id} className={rule.enabled ? '' : 'opacity-60'}>
                <td className="min-w-52">
                  <div className="font-semibold">{getRuleName({ ruleId: rule.id, ruleName: rule.name }, t)}</div>
                  <div className="mt-0.5 font-mono text-2xs text-ink-muted">{rule.id}</div>
                </td>
                <td className="whitespace-nowrap">{describeCondition(rule, t)}</td>
                <td className="whitespace-nowrap tabular-nums">{rule.criticalThreshold ? `${getOperatorSymbol(rule.operator)} ${withUnit(rule.criticalThreshold, getConditionUnit(rule))}` : '—'}</td>
                <td className="text-end tabular-nums">{formatNumber(rule.consecutiveFailures)}</td>
                <td className="text-end whitespace-nowrap tabular-nums">{parseTimeSpan(rule.cooldown) > 0 ? formatUptime(parseTimeSpan(rule.cooldown)) : '—'}</td>
                <td>
                  <SeverityBadge severity={rule.severity} />
                </td>
                <td>
                  <Badge tone={rule.enabled ? 'ok' : 'neutral'}>{t(rule.enabled ? 'Enabled' : 'Disabled')}</Badge>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <p className="border-t border-borderc-subtle px-4 py-2.5 text-2xs text-ink-muted">{t('RulesHint')}</p>
    </section>
  );
};
