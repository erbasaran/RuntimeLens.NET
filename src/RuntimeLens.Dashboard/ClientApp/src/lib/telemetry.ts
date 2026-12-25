import {
  Boxes,
  Cloud,
  Cog,
  Database,
  Globe,
  type LucideIcon,
  MessageSquareShare,
  Search,
  Server,
  Users,
  Workflow,
  Zap,
} from 'lucide-react';
import type { AlertItem, AlertRuleDefinition, HealthState } from '../types';
import { text } from './format';
import type { Translate } from './i18n';

const SYSTEM_NAMES: Record<string, string> = {
  postgresql: 'PostgreSQL',
  mssql: 'SQL Server',
  oracle: 'Oracle',
  mysql: 'MySQL',
  mariadb: 'MariaDB',
  sqlite: 'SQLite',
  db2: 'Db2',
  firebird: 'Firebird',
  cockroachdb: 'CockroachDB',
  clickhouse: 'ClickHouse',
  mongodb: 'MongoDB',
  cassandra: 'Cassandra',
  cosmosdb: 'Cosmos DB',
  couchbase: 'Couchbase',
  dynamodb: 'DynamoDB',
  elasticsearch: 'Elasticsearch',
  opensearch: 'OpenSearch',
  redis: 'Redis',
  memcached: 'Memcached',
  rabbitmq: 'RabbitMQ',
  kafka: 'Kafka',
  servicebus: 'Azure Service Bus',
  eventhubs: 'Azure Event Hubs',
  aws_sqs: 'Amazon SQS',
  aws_sns: 'Amazon SNS',
  nats: 'NATS',
  activemq: 'ActiveMQ',
  grpc: 'gRPC',
  http: 'HTTP',
};

/** Product name of a dependency system, for example "PostgreSQL" for "postgresql". */
export const getSystemName = (system: unknown): string => SYSTEM_NAMES[text(system).toLowerCase()] ?? text(system);

const NODE_ICONS: Record<string, LucideIcon> = {
  clients: Users,
  service: Server,
  database: Database,
  cache: Zap,
  messaging: MessageSquareShare,
  search: Search,
  http: Cloud,
  rpc: Workflow,
};

export const getNodeIcon = (type: string): LucideIcon => NODE_ICONS[type] ?? Boxes;

export function getTypeLabel(type: string, t: Translate): string {
  return t(`DependencyType_${type}`, type);
}

const CATEGORY_KEYS: Record<string, string> = {
  messaging: 'CategoryMessaging',
  search: 'CategorySearch',
  method: 'CategoryMethod',
  custom: 'CategoryCustom',
  background: 'CategoryBackground',
};

/** Technical names stay as they are in the code; descriptive ones are translated. */
export function getCategoryLabel(category: unknown, t: Translate): string {
  const name = text(category);
  if (name.toUpperCase() === 'REDIS') return 'Redis';
  const key = CATEGORY_KEYS[name.toLowerCase()];
  return key ? t(key, name) : name || t('CategoryCustom');
}

const CATEGORY_ICONS: Record<string, LucideIcon> = {
  http: Globe,
  httpclient: Cloud,
  sql: Database,
  redis: Zap,
  messaging: MessageSquareShare,
  search: Search,
  nosql: Database,
  rpc: Workflow,
};

export const getCategoryIcon = (category: unknown): LucideIcon => CATEGORY_ICONS[text(category).toLowerCase()] ?? Cog;

/** Every category keeps its color in all views. The numbers are slots of the chart palette. */
const CATEGORY_SLOTS: Record<string, number> = { http: 0, redis: 1, httpclient: 2, search: 3, messaging: 4, method: 5, sql: 6, nosql: 6, rpc: 7 };

export const getCategorySlot = (category: unknown): number => CATEGORY_SLOTS[text(category).toLowerCase()] ?? 5;

export const SEVERITIES = ['Trace', 'Debug', 'Information', 'Warning', 'Error', 'Critical'] as const;

/** Log and alert severities arrive as names, but older data may hold numbers. */
export function normalizeSeverity(severity: unknown): string {
  if (typeof severity === 'number') return SEVERITIES[severity] ?? String(severity);
  const name = text(severity);
  const lower = name.toLowerCase();
  if (lower === 'info') return 'Information';
  if (lower === 'warn') return 'Warning';
  if (lower === 'fatal') return 'Critical';
  return SEVERITIES.find((s) => s.toLowerCase() === lower) ?? name;
}

export const getSeverityLabel = (severity: unknown, t: Translate): string => {
  const name = normalizeSeverity(severity);
  return t(`Severity${name}`, name);
};

export const getAlertStateLabel = (state: unknown, t: Translate): string => t(`AlertState${text(state)}`, text(state));

export const getHealthLabel = (state: HealthState, t: Translate): string => t(`Health_${state}`, state);

/** Built-in rules have translated names, own rules show the configured one. */
export const isBuiltInRule = (rule: Pick<AlertItem, 'ruleId'>, t: Translate): boolean => Boolean(rule.ruleId) && t(`Rule_${rule.ruleId}`, '') !== '';
export const getRuleName = (rule: Pick<AlertItem, 'ruleId' | 'ruleName'>, t: Translate): string => t(`Rule_${rule.ruleId ?? ''}`, text(rule.ruleName));

const CONDITION_UNITS: Record<string, string> = {
  SlowRequest: 'ms',
  SlowSql: 'ms',
  SlowRedis: 'ms',
  P95Latency: 'ms',
  P99Latency: 'ms',
  ErrorRate: '%',
  CpuUsage: '%',
  HighMemoryAllocation: 'MB',
  ProcessMemoryMb: 'MB',
};

export const getConditionUnit = (rule: Pick<AlertRuleDefinition, 'conditionType'>): string => CONDITION_UNITS[rule.conditionType] ?? '';

export const getOperatorSymbol = (operator: unknown): string =>
  ({ GreaterThan: '>', GreaterThanOrEqual: '≥', LessThan: '<', LessThanOrEqual: '≤' })[text(operator)] ?? text(operator);

/** Seconds of a .NET time span such as "00:05:00" or "1.02:00:00". */
export function parseTimeSpan(value: unknown): number {
  const match = /^(?:(\d+)\.)?(\d+):(\d+):(\d+)/.exec(text(value));
  return match ? Number(match[1] ?? 0) * 86_400 + Number(match[2]) * 3600 + Number(match[3]) * 60 + Number(match[4]) : 0;
}
