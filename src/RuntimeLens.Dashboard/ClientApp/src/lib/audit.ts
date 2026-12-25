import type { Translate } from './i18n';
import { formatDuration, formatNumber } from './format';

/** Details which only repeat the action column. */
const REDUNDANT = new Set([
  'Interactive dashboard sign-in',
  'Signed out of dashboard',
  'Acknowledged alert',
  'Cleared active alerts',
  'Deleted custom dashboard',
  'Deleted notification channel',
  'Cleared captured traces, logs, metrics, and alerts',
  'No fields changed',
]);

const FIXED: Record<string, string> = {
  'Rate limit exceeded': 'AuditDetailRateLimited',
  'Security verification challenge failed': 'AuditDetailChallengeFailed',
  'Invalid credentials or disabled account': 'AuditDetailInvalidCredentials',
  'All notification channels disabled': 'AuditDetailNoChannel',
  'Public sharing disabled': 'AuditDetailShareOff',
  displayName: 'DisplayName',
  passwordChanged: 'AuditDetailPassword',
  passwordReset: 'AuditDetailPassword',
  activated: 'AuditDetailActivated',
  deactivated: 'AuditDetailDeactivated',
};

const FIELD_LABELS: Record<string, string> = {
  role: 'Role',
  scope: 'ServiceAccessScope',
  type: 'ChannelTypeLabel',
  minseverity: 'MinSeverity',
  cooldown: 'ChannelCooldownLabel',
  defaultcooldownminutes: 'ChannelCooldownLabel',
};

function fieldText(t: Translate, name: string, value: string): string {
  const field = name.toLowerCase();
  if (field === 'enabled') return t(value === 'True' ? 'Enabled' : 'Disabled');
  const label = FIELD_LABELS[field];
  if (!label) return `${name}: ${value}`;
  let text = value;
  if (field === 'role') text = t(`Role${value}`, value);
  else if (field === 'minseverity') text = t(`Severity${value === 'Info' ? 'Information' : value}`, value);
  else if (field === 'scope') text = value === 'AllServices' ? t('AllServices') : value.replace(/^(Services=)?\[|\]$/g, '').replace(/,\s*/g, ', ') || '—';
  else if (field.includes('cooldown')) text = /^\d+m?$/.test(value) ? `${formatNumber(parseInt(value, 10))} ${t('MinutesUnitShort')}` : t('AuditDetailDefault');
  return `${t(label)}: ${text}`;
}

/**
 * Audit entries are stored in English and independent of the reader's language. This turns the details written by RuntimeLens into
 * the language of the reader; anything unknown (for example an error of the mail server) is shown as stored.
 */
export function auditDetails(t: Translate, details: string | null | undefined): string {
  const text = (details ?? '').trim();
  if (!text || REDUNDANT.has(text)) return '—';
  if (FIXED[text]) return t(FIXED[text]);

  let match = /^Exported (\d+) (?:trace|log)\(s\)$/.exec(text);
  if (match) return t('AuditDetailExported', { count: formatNumber(Number(match[1])) });
  match = /^Dashboard ID: \S+, widgets: (\d+)$/.exec(text);
  if (match) return t('AuditDetailWidgets', { count: formatNumber(Number(match[1])) });
  match = /^Delivered in ([\d.,]+) ms$/.exec(text);
  if (match) return t('AuditDetailDelivered', { duration: formatDuration(Number(match[1].replace(',', '.'))) });
  match = /^Public sharing enabled \(maxRange=(\w+)\)$/.exec(text);
  if (match) return `${t('MaxPublicWindow')}: ${match[1]}`;
  match = /^Deleted user \((\w+)\)$/.exec(text);
  if (match) return `${t('Role')}: ${t(`Role${match[1]}`, match[1])}`;
  match = /^Deleted (\w+) channel$/.exec(text);
  if (match) return `${t('ChannelTypeLabel')}: ${match[1]}`;
  match = /^Enabled: (.+)$/.exec(text);
  if (match) return `${t('Enabled')}: ${match[1]}`;

  // "a, name=value, name=[x, y]": commas inside brackets belong to the value.
  const parts = text.split(/,\s*(?![^[]*\])/);
  if (!parts.every((part) => FIXED[part] || /^\w+=/.test(part))) return text;
  return parts.map((part) => (FIXED[part] ? t(FIXED[part]) : fieldText(t, part.slice(0, part.indexOf('=')), part.slice(part.indexOf('=') + 1)))).join(' · ');
}
