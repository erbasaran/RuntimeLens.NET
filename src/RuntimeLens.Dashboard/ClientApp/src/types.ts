export type NavViewId =
  | 'overview'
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

declare global {
  interface Window {
    __RUNTIMELENS_CONFIG__?: RuntimeLensBootConfig;
  }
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
  privateMemoryBytes: number;
  allocationRateBytesPerSec: number;
  gen0Collections: number;
  gen1Collections: number;
  gen2Collections: number;
  lohSizeBytes: number;
  gcPauseTimePercentage: number;
  threadCount: number;
  completionPortThreads: number;
  pendingWorkItems: number;
  processExceptionCount: number;
  uptimeSeconds: number;
  frameworkDescription: string;
  osDescription: string;
  processorCount: number;
  storageMode: string;
  samplingRate: number;
}

export interface OverviewResponse {
  totalTraces: number;
  successCount: number;
  rps: number;
  avgLatencyMs: number;
  p50LatencyMs: number;
  p95LatencyMs: number;
  p99LatencyMs: number;
  maxLatencyMs: number;
  activeAlerts: number;
  memoryAllocatedBytes: number;
  errorCount: number;
  errorRatePercent: number;
  exceptionCount: number;
  slowCount: number;
  slowThresholdMs: number;
  categoryBreakdown: Array<{
    category: string;
    count: number;
    avgLatencyMs: number;
    errorCount: number;
  }>;
  topSlowOperations: Array<{
    operationName: string;
    category: string;
    count: number;
    avgLatencyMs: number;
    p95LatencyMs: number;
    maxLatencyMs: number;
    errorCount: number;
    avgMemoryBytes: number;
  }>;
  topBusiestOperations: Array<{
    operationName: string;
    category: string;
    count: number;
    avgLatencyMs: number;
    p95LatencyMs: number;
    maxLatencyMs: number;
    errorCount: number;
    avgMemoryBytes: number;
  }>;
  recentTimeline: Array<{
    traceId: string;
    spanId: string;
    operationName: string;
    category: string;
    startTimestampUtc: string;
    durationMs: number;
    memoryAllocatedBytes: number;
    hasError: boolean;
    isSlow: boolean;
  }>;
  recentErrors: Array<{
    traceId: string;
    spanId: string;
    operationName: string;
    exceptionType: string;
    message: string;
    timestampUtc: string;
  }>;
  recentAlerts: AlertItem[];
  runtime: RuntimeInfo;
  pipelineStats: PipelineStats;
  dimensions: {
    services: string[];
    environments: string[];
    instances: string[];
  };
}

export interface PagedResult<T> {
  items: T[];
  totalCount: number;
  page: number;
  pageSize: number;
  totalPages: number;
}

export interface DiagnosticTag {
  key: string;
  value: string;
}

export interface DiagnosticMetric {
  name: string;
  value: number;
  unit: string;
}

export interface ExceptionInfo {
  type: string;
  message: string;
  stackTrace?: string;
  source?: string;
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
  sqlDetails?: {
    commandText: string;
    database: string;
    provider: string;
    durationMs: number;
    isSuccess: boolean;
    isTransaction: boolean;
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
  callTree?: CallTreeNode | null;
  tags: DiagnosticTag[];
  metrics: DiagnosticMetric[];
  logs: string[];
  baggage?: Record<string, string>;
}

export interface TraceDetail extends TraceSnapshot {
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

export interface ApmResponse {
  totalRequests: number;
  statusDistribution: {
    s2xx: number;
    s3xx: number;
    s4xx: number;
    s5xx: number;
  };
  endpoints: Array<{
    endpoint: string;
    category: string;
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
  }>;
}

export interface DependenciesResponse {
  database: {
    count: number;
    errorCount: number;
    slowCount: number;
    avgDurationMs: number;
    items: Array<{
      traceId: string;
      spanId: string;
      operationName: string;
      commandText: string;
      database: string;
      provider: string;
      isTransaction: boolean;
      durationMs: number;
      isSuccess: boolean;
      errorMessage: string;
      timestampUtc: string;
    }>;
  };
  redis: {
    count: number;
    errorCount: number;
    slowCount: number;
    avgDurationMs: number;
    items: Array<{
      traceId: string;
      spanId: string;
      command: string;
      key: string;
      endpoint: string;
      durationMs: number;
      isSuccess: boolean;
      isTimeout: boolean;
      errorMessage: string;
      timestampUtc: string;
    }>;
  };
  outgoingHttp: {
    count: number;
    errorCount: number;
    avgDurationMs: number;
    items: Array<{
      traceId: string;
      spanId: string;
      method: string;
      host: string;
      url: string;
      statusCode: number;
      durationMs: number;
      isTimeout: boolean;
      errorMessage: string;
      timestampUtc: string;
    }>;
  };
}

export interface MetricPoint {
  timestampUtc: string;
  name: string;
  type: string;
  value: number;
  unit: string;
  serviceName?: string;
  tags?: Record<string, string>;
}

export interface MetricsResponse {
  names: string[];
  selected: string;
  latest: MetricPoint[];
  series: MetricPoint[];
}

export interface RuntimeSnapshot {
  timestampUtc: string;
  cpuUsagePercent: number;
  workingSetBytes: number;
  privateMemoryBytes: number;
  managedHeapBytes: number;
  allocationRateBytesPerSec: number;
  gen0Collections: number;
  gen1Collections: number;
  gen2Collections: number;
  lohSizeBytes: number;
  gcPauseTimePercentage: number;
  threadPoolWorkerThreads: number;
  threadPoolCompletionPortThreads: number;
  threadPoolQueueLength: number;
  exceptionCount: number;
  uptimeSeconds: number;
  frameworkDescription: string;
  osDescription: string;
  processorCount: number;
}

export interface RuntimeResponse {
  live: RuntimeSnapshot;
  history: RuntimeSnapshot[];
}

export interface ExceptionsResponse {
  totalExceptions: number;
  groups: Array<{
    exceptionType: string;
    count: number;
    lastSeenUtc: string;
    latestMessage: string;
    affectedEndpoints: string[];
    latestTraceId: string;
  }>;
  occurrences: Array<{
    traceId: string;
    spanId: string;
    operationName: string;
    endpoint: string;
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
  consecutiveFailures: number;
  cooldownSeconds: number;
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
  features: Record<string, boolean>;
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
  baseTrace: {
    traceId: string;
    spanId: string;
    operationName: string;
    category: string;
    durationMs: number;
    memoryAllocatedBytes: number;
    gen0Collections: number;
    gen1Collections: number;
    gen2Collections: number;
    hasError: boolean;
    startTimestampUtc: string;
  };
  targetTrace: {
    traceId: string;
    spanId: string;
    operationName: string;
    category: string;
    durationMs: number;
    memoryAllocatedBytes: number;
    gen0Collections: number;
    gen1Collections: number;
    gen2Collections: number;
    hasError: boolean;
    startTimestampUtc: string;
  };
}
