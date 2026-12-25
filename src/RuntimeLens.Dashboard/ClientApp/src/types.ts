export type NavViewId =
  | 'overview'
  | 'topology'
  | 'dashboards'
  | 'logs'
  | 'traces'
  | 'apm'
  | 'dependencies'
  | 'metrics'
  | 'exceptions'
  | 'alerts'
  | 'users'
  | 'profile'
  | 'settings';

export type DashboardUserRole = 'Viewer' | 'Operator' | 'Admin';

export interface CurrentUserInfo {
  id: string;
  username: string;
  displayName: string;
  role: DashboardUserRole;
  isRoot: boolean;
  allServicesAccess?: boolean;
  allowedServices?: string[];
}

export interface DashboardUserDto {
  id: string;
  username: string;
  displayName: string;
  role: DashboardUserRole;
  isRoot: boolean;
  isActive: boolean;
  allServicesAccess: boolean;
  allowedServices: string[];
  createdAtUtc: string;
  updatedAtUtc?: string;
  lastLoginAtUtc?: string | null;
}

export interface AuditEntryDto {
  id: string;
  timestampUtc: string;
  username: string;
  role: string;
  action: string;
  target: string;
  details: string;
  ipAddress: string;
  success: boolean;
}

export interface AltchaChallengeDto {
  algorithm: string;
  challenge: string;
  maxnumber: number;
  salt: string;
  signature: string;
}

export type TimeRangePreset = string;

export interface LanguageInfo {
  code: string;
  nativeName: string;
  englishName: string;
  direction: 'ltr' | 'rtl';
}

export interface RuntimeLensBootConfig {
  routePrefix: string;
  defaultLanguage: string;
  defaultDir: 'ltr' | 'rtl';
  defaultTheme: 'dark' | 'light';
  defaultTimeRange?: string;
  useUtcTimestamp: boolean;
  basicAuthEnabled: boolean;
  userManagementEnabled?: boolean;
  loginMode?: boolean;
  altchaRequired?: boolean;
  currentUser?: CurrentUserInfo | null;
  publicDashboardsEnabled?: boolean;
  publicMode?: boolean;
  publicToken?: string;
  slowThresholdMs: number;
  iconUrl: string;
  supportedLanguages: LanguageInfo[];
  i18n: Record<string, Record<string, string>>;
}

export interface GlobalFilterState {
  range: TimeRangePreset;
  from: string;
  to: string;
  service: string;
  env: string;
  instance: string;
}

export interface PipelineStats {
  enqueuedCount: number;
  processedCount: number;
  droppedCount: number;
  failedCount: number;
  currentQueueDepth: number;
  batchesFlushed: number;
  lastFlushUtc?: string | null;
}

export interface RuntimeInfo {
  cpuUsagePercent: number;
  gcHeapBytes: number;
  workingSetBytes: number;
  gen0Collections: number;
  gen1Collections: number;
  gen2Collections: number;
  gcPauseTimePercentage: number;
  threadCount: number;
  pendingWorkItems: number;
  uptimeSeconds: number;
  frameworkDescription: string;
  osDescription: string;
  processorCount: number;
  serviceName: string;
  storageMode: string;
  samplingRate: number;
}

export interface SeriesPoint {
  timestampUtc: string;
  count: number;
  errorCount: number;
  avgMs: number;
  p50Ms: number;
  p95Ms: number;
  p99Ms: number;
}

export interface TimeSeries {
  stepSeconds: number;
  points: SeriesPoint[];
}

export interface OperationStats {
  operationName: string;
  category: string;
  kind: string;
  serviceName: string;
  count: number;
  rps: number;
  errorCount: number;
  errorRatePercent: number;
  slowCount: number;
  avgLatencyMs: number;
  p50LatencyMs: number;
  p95LatencyMs: number;
  p99LatencyMs: number;
  maxLatencyMs: number;
  avgMemoryBytes: number;
  impactPercent: number;
}

export interface Dimensions {
  services: string[];
  environments: string[];
  instances: string[];
  categories: string[];
}

export interface StatusResponse {
  version: string;
  storageMode: string;
  activeAlerts: number;
  dimensions: Dimensions;
}

export interface OverviewResponse {
  fromUtc: string;
  toUtc: string;
  totalTraces: number;
  successCount: number;
  rps: number;
  avgLatencyMs: number;
  p50LatencyMs: number;
  p95LatencyMs: number;
  p99LatencyMs: number;
  maxLatencyMs: number;
  activeAlerts: number;
  errorCount: number;
  errorRatePercent: number;
  exceptionCount: number;
  slowCount: number;
  slowThresholdMs: number;
  previous: {
    totalTraces: number;
    rps: number;
    avgLatencyMs: number;
    p95LatencyMs: number;
    errorCount: number;
    errorRatePercent: number;
  } | null;
  series: TimeSeries;
  categoryBreakdown: Array<{ category: string; count: number; avgLatencyMs: number; errorCount: number }>;
  topSlowOperations: OperationStats[];
  topBusiestOperations: OperationStats[];
  recentErrors: TraceListItem[];
  recentAlerts: AlertItem[];
  runtime: RuntimeInfo;
  pipelineStats: PipelineStats;
}

export type HealthState = 'healthy' | 'warning' | 'critical' | 'idle';

export interface TopologyNode {
  id: string;
  /** "clients", "service", or a dependency type. */
  type: string;
  system: string;
  label: string;
  target: string;
  status: HealthState;
  count: number;
  rps: number;
  errorCount: number;
  errorRatePercent: number;
  avgLatencyMs: number;
  p95LatencyMs: number;
  instanceCount: number;
  activeAlerts: number;
  environments: string[];
  operations: OperationStats[];
  series: SeriesPoint[];
}

export interface TopologyEdge {
  id: string;
  source: string;
  target: string;
  type: string;
  status: HealthState;
  /** Null when the connection is known but its calls cannot be attributed. */
  count: number | null;
  rps: number;
  errorCount: number;
  errorRatePercent: number;
  avgLatencyMs: number;
  p95LatencyMs: number;
}

export interface TopologyResponse {
  fromUtc: string;
  toUtc: string;
  nodes: TopologyNode[];
  edges: TopologyEdge[];
  hiddenNodeCount: number;
}

export interface PagedResult<T> {
  items: T[];
  totalCount: number;
  /** The store stopped counting; there are at least this many entries. */
  isTotalCapped?: boolean;
  page: number;
  pageSize: number;
  totalPages: number;
}

export interface DependencyInfo {
  system: string;
  type: string;
  target: string;
  name: string;
}

export interface TraceListItem {
  traceId: string;
  spanId: string;
  parentSpanId: string;
  operationName: string;
  endpoint: string;
  category: string;
  kind: string;
  isEntry: boolean;
  serviceName: string;
  environment: string;
  instanceId: string;
  httpStatusCode: number | null;
  startTimestampUtc: string;
  durationMs: number;
  memoryAllocatedBytes: number;
  hasError: boolean;
  isSlow: boolean;
  dependency: DependencyInfo | null;
  /** Statement, address, command, or destination of the call. */
  detail: string;
  exceptionType: string;
  errorMessage: string;
}

export interface ExceptionInfo {
  type: string;
  message: string;
  stackTrace?: string;
  source?: string;
  innerException?: ExceptionInfo | null;
}

export interface CallTreeNode {
  id: string;
  operationName: string;
  component: string;
  startTimestampUtc: string;
  durationMs: number;
  memoryAllocatedBytes: number;
  metadata?: Record<string, string>;
  children: CallTreeNode[];
}

export interface TraceSnapshot {
  traceId: string;
  spanId: string;
  parentSpanId?: string;
  operationName: string;
  category: string;
  kind?: string;
  serviceName?: string;
  environment?: string;
  instanceId?: string;
  endpoint?: string;
  httpStatusCode?: number | null;
  startTimestampUtc: string;
  durationMs: number;
  memoryAllocatedBytes: number;
  gen0Collections: number;
  gen1Collections: number;
  gen2Collections: number;
  threadId: number;
  threadName?: string;
  exception?: ExceptionInfo | null;
  dependency?: DependencyInfo | null;
  sqlDetails?: {
    commandText: string;
    database: string;
    provider: string;
    dataSource?: string;
    durationMs: number;
    isSuccess: boolean;
    isTransaction: boolean;
    rowsAffected?: number | null;
    errorMessage?: string;
  } | null;
  httpDetails?: {
    method: string;
    url: string;
    routeTemplate?: string;
    host?: string;
    statusCode: number;
    durationMs: number;
    isOutgoing: boolean;
    isTimeout: boolean;
    errorMessage?: string;
  } | null;
  redisDetails?: {
    command: string;
    key?: string;
    endpoint?: string;
    durationMs: number;
    isSuccess: boolean;
    isTimeout: boolean;
    errorMessage?: string;
  } | null;
  messagingDetails?: {
    system: string;
    operation: string;
    destination: string;
    server?: string;
    messageId?: string;
    consumerGroup?: string;
    errorMessage?: string;
  } | null;
  callTree?: CallTreeNode | null;
  tags: Array<{ key: string; value: string }>;
  metrics: Array<{ name: string; value: number; unit: string }>;
  logs: string[];
  baggage?: Record<string, string>;
}

export interface TraceDetail extends TraceSnapshot {
  hasError: boolean;
  isEntry: boolean;
  totalSpanCount: number;
  spans: TraceSnapshot[];
  correlatedLogs: LogRecord[];
}

export interface LogRecord {
  id: string;
  timestampUtc: string;
  severity: string;
  category: string;
  message: string;
  serviceName?: string;
  environment?: string;
  instanceId?: string;
  traceId?: string;
  spanId?: string;
  correlationId?: string;
  endpoint?: string;
  exception?: ExceptionInfo | null;
  properties?: Record<string, string>;
}

export type EndpointStats = Omit<OperationStats, 'operationName'> & { endpoint: string };

export interface ApmResponse {
  totalRequests: number;
  rps: number;
  avgLatencyMs: number;
  p50LatencyMs: number;
  p95LatencyMs: number;
  p99LatencyMs: number;
  errorRatePercent: number;
  statusDistribution: { s2xx: number; s3xx: number; s4xx: number; s5xx: number };
  series: TimeSeries;
  endpoints: EndpointStats[];
}

export interface DependencyStats {
  id: string;
  type: string;
  system: string;
  target: string;
  name: string;
  count: number;
  rps: number;
  errorCount: number;
  errorRatePercent: number;
  slowCount: number;
  avgLatencyMs: number;
  p95LatencyMs: number;
  maxLatencyMs: number;
  impactPercent: number;
  services: string[];
  operations: OperationStats[];
}

export interface DependenciesResponse {
  types: Array<{
    type: string;
    count: number;
    errorCount: number;
    errorRatePercent: number;
    slowCount: number;
    slowThresholdMs: number;
    avgLatencyMs: number;
    p95LatencyMs: number;
  }>;
  series: TimeSeries;
  dependencies: DependencyStats[];
}

export interface MetricPoint {
  name: string;
  type: string;
  value: number;
  unit: string;
  serviceName?: string;
  instanceId?: string;
}

export interface MetricsResponse {
  names: string[];
  selected: string;
  unit: string;
  type: string | null;
  latest: MetricPoint[];
  series: Array<{ label: string; latest: number; points: Array<{ timestampUtc: string; value: number }> }>;
}

export interface RuntimePoint {
  timestampUtc: string;
  cpuUsagePercent: number;
  workingSetBytes: number;
  managedHeapBytes: number;
  allocationRateBytesPerSec: number;
  gcPauseTimePercentage: number;
  gen0Collections: number;
  gen1Collections: number;
  gen2Collections: number;
  threadPoolWorkerThreads: number;
  threadPoolQueueLength: number;
  exceptionCount: number;
}

export interface RuntimeSnapshot extends RuntimePoint {
  serviceName: string;
  environment: string;
  instanceId: string;
  privateMemoryBytes: number;
  lohSizeBytes: number;
  threadPoolCompletionPortThreads: number;
  uptimeSeconds: number;
  frameworkDescription: string;
  osDescription: string;
  processorCount: number;
}

export interface RuntimeInstance {
  latest: RuntimeSnapshot;
  /** The process that serves this page. */
  isHost: boolean;
  history: RuntimePoint[];
}

export interface RuntimeResponse {
  instances: RuntimeInstance[];
}

export interface ExceptionsResponse {
  totalExceptions: number;
  series: TimeSeries;
  groups: Array<{
    exceptionType: string;
    count: number;
    services: string[];
    affectedEndpoints: string[];
    lastSeenUtc: string | null;
    latestMessage: string;
    latestTraceId: string;
    latestSpanId: string;
  }>;
  occurrences: Array<{
    traceId: string;
    spanId: string;
    serviceName: string;
    operationName: string;
    endpoint: string;
    category: string;
    type: string;
    message: string;
    stackTrace?: string;
    timestampUtc: string;
  }>;
}

export interface AlertItem {
  id: string;
  ruleId?: string;
  ruleName: string;
  message: string;
  severity: string;
  state: string;
  traceId?: string;
  operationName?: string;
  serviceName?: string;
  triggerValue?: number;
  thresholdValue?: number;
  timestampUtc: string;
  acknowledgedAtUtc?: string | null;
  acknowledgedBy?: string | null;
  resolvedAtUtc?: string | null;
}

export interface AlertRuleDefinition {
  id: string;
  name: string;
  description: string;
  enabled: boolean;
  severity: string;
  conditionType: string;
  operator: string;
  threshold: number;
  criticalThreshold?: number | null;
  consecutiveFailures: number;
  cooldown?: string;
  cooldownSeconds?: number;
  metricName?: string;
}

export interface AlertsBundle {
  active: AlertItem[];
  history: AlertItem[];
  rules: AlertRuleDefinition[];
}

export interface EmailNotificationConfigDto {
  enabled: boolean;
  host: string;
  port: number;
  useSsl: boolean;
  username: string;
  password: string;
  hasPassword?: boolean;
  fromAddress: string;
  fromName: string;
  recipients: string;
  subjectPrefix: string;
  dashboardBaseUrl: string;
  minimumSeverity: 'Info' | 'Warning' | 'Critical';
}

export interface WebhookNotificationConfigDto {
  enabled: boolean;
  url: string;
  httpMethod: 'POST' | 'PUT' | 'PATCH';
  authType: 'None' | 'Bearer' | 'Basic' | 'ApiKeyHeader';
  authHeaderName: string;
  authToken: string;
  hasAuthToken?: boolean;
  customHeaders: Record<string, string>;
  customPayloadTemplate: string;
  timeoutSeconds: number;
  minimumSeverity: 'Info' | 'Warning' | 'Critical';
}

export interface TelegramNotificationConfigDto {
  enabled: boolean;
  botToken: string;
  hasBotToken?: boolean;
  chatId: string;
  messageThreadId?: number | null;
  disableNotification: boolean;
  dashboardBaseUrl: string;
  minimumSeverity: 'Info' | 'Warning' | 'Critical';
}

export interface AlertNotificationSettingsDto {
  updatedAtUtc?: string;
  email: EmailNotificationConfigDto;
  webhook: WebhookNotificationConfigDto;
  telegram: TelegramNotificationConfigDto;
}

export type NotificationChannelType = 'Email' | 'Webhook' | 'Telegram';

export interface NotificationChannelDto {
  id: string;
  name: string;
  type: NotificationChannelType;
  enabled: boolean;
  minimumSeverity: 'Info' | 'Warning' | 'Critical';
  cooldownMinutes?: number | null;
  serviceFilter: string[];
  targetSummary?: string;
  createdAtUtc?: string;
  updatedAtUtc?: string;
  email?: EmailNotificationConfigDto | null;
  webhook?: WebhookNotificationConfigDto | null;
  telegram?: TelegramNotificationConfigDto | null;
}

export interface NotificationDeliveryDto {
  id: string;
  timestampUtc: string;
  channelId?: string;
  channelName?: string;
  channel: string;
  target: string;
  ruleName: string;
  severity: string;
  isTest: boolean;
  success: boolean;
  statusCode?: number | null;
  durationMs: number;
  errorMessage?: string;
}

export interface NotificationBundleResponse {
  defaultCooldownMinutes: number;
  updatedAtUtc?: string;
  channels: NotificationChannelDto[];
  settings: AlertNotificationSettingsDto;
  recentDeliveries: NotificationDeliveryDto[];
}

export type WidgetType =
  | 'KpiCard'
  | 'LineChart'
  | 'AreaChart'
  | 'BarChart'
  | 'StackedBar'
  | 'PieChart'
  | 'DonutChart'
  | 'DataTable'
  | 'Gauge'
  | 'Heatmap'
  | 'TopN'
  | 'LogStream'
  | 'TraceTimeline'
  | 'Histogram'
  | 'StatPanel';

export type WidgetDataSource =
  | 'OverviewKpis'
  | 'LatencySeries'
  | 'ThroughputSeries'
  | 'ErrorRateSeries'
  | 'StatusDistribution'
  | 'SlowestEndpoints'
  | 'BusiestEndpoints'
  | 'EndpointTable'
  | 'RuntimeCpuSeries'
  | 'RuntimeMemorySeries'
  | 'RuntimeGcSeries'
  | 'RuntimeThreadPoolSeries'
  | 'CustomMetricSeries'
  | 'RecentLogs'
  | 'RecentTraces'
  | 'LatencyHistogram'
  | 'LatencyHeatmap'
  | 'DependencyBreakdown'
  | 'ExceptionBreakdown'
  | 'ActiveAlerts';

export interface DashboardWidget {
  id: string;
  title: string;
  description?: string;
  type: WidgetType;
  dataSource: WidgetDataSource;
  x: number;
  y: number;
  w: number;
  h: number;
  metricName?: string;
  category?: string;
  limit?: number;
  warningThreshold?: number | null;
  criticalThreshold?: number | null;
}

export interface DashboardDefinition {
  id: string;
  name: string;
  description?: string;
  isDefault?: boolean;
  schemaVersion?: number;
  isPublic?: boolean;
  publicToken?: string | null;
  publicExpiresAtUtc?: string | null;
  publicMaxTimeRange?: string;
  publicAllowTimeRangeSelection?: boolean;
  widgets: DashboardWidget[];
}

export interface DashboardShareResponse {
  id: string;
  isPublic: boolean;
  publicToken: string | null;
  publicPath: string | null;
  publicExpiresAtUtc: string | null;
  publicMaxTimeRange: string;
  publicAllowTimeRangeSelection: boolean;
  hiddenSensitiveWidgetCount: number;
}

export interface PublicDashboardWidgetMeta {
  id: string;
  title: string;
  description?: string;
  type: WidgetType;
  w: number;
  h: number;
  warningThreshold?: number | null;
  criticalThreshold?: number | null;
}

export interface PublicDashboardMeta {
  name: string;
  description?: string;
  updatedAtUtc: string;
  expiresAtUtc?: string | null;
  allowTimeRangeSelection: boolean;
  maxTimeRange: string;
  defaultRange: string;
  allowedRanges: string[];
  cacheSeconds: number;
  widgets: PublicDashboardWidgetMeta[];
}

/** Results of all widgets of a shared dashboard. A widget that could not be loaded has none. */
export interface PublicDashboardResults {
  range: string;
  results: Record<string, WidgetQueryResult | null>;
}

export interface WidgetSeriesPoint {
  label: string;
  value: number;
  secondaryValue?: number | null;
  timestampUtc?: string | null;
  category?: string;
  metadata?: Record<string, string>;
}

export interface WidgetQueryResult {
  dataSource?: WidgetDataSource;
  primaryValue: number;
  secondaryValue?: number | null;
  unit?: string;
  summary?: string;
  points?: WidgetSeriesPoint[];
  columns?: string[];
  rows?: Array<Record<string, string>>;
}

export interface SettingsResponse {
  serviceName: string;
  environment: string;
  instanceId: string;
  version: string;
  features: Record<string, boolean>;
  sampling: { rate: number };
  collector: { sentBatches: number; droppedBatches: number; queuedBatches: number; lastSuccessUtc: string | null; lastError: string } | null;
  pipeline: {
    queueCapacity: number;
    batchSize: number;
    flushIntervalMs: number;
    dropPolicy: string;
    stats: PipelineStats;
  };
  storage: {
    providerName: string;
    traceCount: number;
    logCount: number;
    metricCount: number;
    alertCount: number;
    dashboardCount: number;
    estimatedSizeBytes?: number;
    approximateDiskBytes?: number;
    partitionCount?: number;
  };
  retention: {
    enforceTimeRetention?: boolean;
    enforceRowCaps?: boolean;
    tracesDays: number;
    logsDays: number;
    metricsDays: number;
    alertsDays: number;
    maxDiskBytes: number;
    diskLowWatermarkRatio?: number;
  };
  publicDashboards?: {
    enabled: boolean;
    rateLimitPerMinute: number;
    cacheDurationSeconds: number;
    maxAllowedTimeRange: string;
    allowIframeEmbedding: boolean;
  };
  masking: {
    enabled: boolean;
    maskSqlParameters: boolean;
    maskConnectionStrings: boolean;
    maskCreditCards: boolean;
    maskEmails: boolean;
    sensitiveKeysCount: number;
  };
  security: {
    basicAuthEnabled: boolean;
    userManagementEnabled?: boolean;
    altchaRequired?: boolean;
    authenticatedUser: string;
    authorizationPolicyConfigured: boolean;
    rbacConfigured: boolean;
    csrfProtectionEnabled: boolean;
    allowAnonymousInProduction: boolean;
    rateLimitPerMinute: number;
  };
}

export interface CompareResponse {
  comparison: {
    baseTraceId: string;
    targetTraceId: string;
    durationDeltaMs: number;
    durationChangePercentage: number;
    memoryDeltaBytes: number;
    memoryChangePercentage: number;
    gen0Delta: number;
    gen1Delta: number;
    gen2Delta: number;
    hasExceptionChange: boolean;
  };
  baseTrace: CompareSide;
  targetTrace: CompareSide;
}

export interface CompareSide {
  traceId: string;
  spanId: string;
  operationName: string;
  serviceName: string;
  category: string;
  durationMs: number;
  memoryAllocatedBytes: number;
  gen0Collections: number;
  gen1Collections: number;
  gen2Collections: number;
  hasError: boolean;
  startTimestampUtc: string;
}
