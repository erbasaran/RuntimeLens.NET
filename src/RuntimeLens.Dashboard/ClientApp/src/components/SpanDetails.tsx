import React from 'react';
import { Copy } from 'lucide-react';
import type { ExceptionInfo, TraceSnapshot } from '../types';
import { copyToClipboard } from '../lib/api';
import { formatBytes, formatNumber, formatTimestamp, text } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { getSystemName } from '../lib/telemetry';
import { Badge, Fact, type Notify } from './UiPrimitives';

export const CopyButton: React.FC<{ value: string; notify: Notify; label?: string }> = ({ value, notify, label }) => {
  const { t } = usePrefs();
  return (
    <button
      type="button"
      onClick={async (event) => {
        event.stopPropagation();
        const isCopied = await copyToClipboard(value);
        notify(t(isCopied ? 'CopiedToClipboard' : 'CopyFailed'), isCopied ? 'ok' : 'error');
      }}
      title={label ?? t('Copy')}
      aria-label={label ?? t('Copy')}
      className="inline-flex h-6 w-6 shrink-0 items-center justify-center rounded-md text-ink-muted hover:bg-surface-3 hover:text-ink-primary"
    >
      <Copy className="h-3.5 w-3.5" />
    </button>
  );
};

export const CodeBlock: React.FC<{ title: string; code: string; notify: Notify; isError?: boolean; extra?: React.ReactNode }> = ({ title, code, notify, isError, extra }) => (
  <div>
    <div className="mb-1 flex min-h-6 items-center justify-between gap-2">
      <span className="rl-label">{title}</span>
      <span className="flex items-center gap-1.5">
        {extra}
        <CopyButton value={code} notify={notify} />
      </span>
    </div>
    <pre className={`rl-code max-h-80 whitespace-pre-wrap ${isError ? 'rl-code-error' : ''}`}>{code}</pre>
  </div>
);

export const ExceptionBlock: React.FC<{ exception: ExceptionInfo; notify: Notify }> = ({ exception, notify }) => {
  const { t } = usePrefs();
  return <CodeBlock isError notify={notify} title={t('ExceptionDetails')} code={[`${exception.type}: ${exception.message}`, exception.stackTrace].filter(Boolean).join('\n')} />;
};

const KeyValueTable: React.FC<{ title: string; rows: Array<[string, string]> }> = ({ title, rows }) => (
  <div>
    <div className="rl-label mb-1">{title}</div>
    <div className="overflow-hidden rounded-lg border border-borderc-subtle">
      <table className="w-full text-xs">
        <tbody>
          {rows.map(([key, value], index) => (
            <tr key={`${key}-${index}`} className="border-b border-borderc-subtle last:border-b-0">
              <td className="w-2/5 px-3 py-1.5 align-top font-mono text-2xs break-words text-ink-secondary">{key}</td>
              <td className="px-3 py-1.5 align-top font-mono text-2xs break-all text-ink-primary">{value || '—'}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  </div>
);

/** Everything that was recorded for one span. */
export const SpanDetails: React.FC<{ span: TraceSnapshot; notify: Notify }> = ({ span, notify }) => {
  const { t } = usePrefs();
  const { sqlDetails: sql, httpDetails: http, redisDetails: redis, messagingDetails: messaging, dependency } = span;
  const errorMessage = [sql?.errorMessage, http?.errorMessage, redis?.errorMessage, messaging?.errorMessage].find(Boolean);
  const isTimeout = http?.isTimeout || redis?.isTimeout;
  const collections = [span.gen0Collections, span.gen1Collections, span.gen2Collections];

  return (
    <div className="space-y-4">
      <dl className="grid grid-cols-2 gap-x-4 gap-y-3 sm:grid-cols-3 lg:grid-cols-4">
        <Fact label={t('LabelService')}>{span.serviceName}</Fact>
        <Fact label={t('LabelEnvironment')}>{span.environment}</Fact>
        <Fact label={t('LabelInstance')} mono>
          {span.instanceId}
        </Fact>
        <Fact label={t('StartTime')}>{formatTimestamp(span.startTimestampUtc)}</Fact>
        {dependency && (
          <Fact label={t('Dependency')}>
            {getSystemName(dependency.system)}
            {dependency.target && <span className="block font-mono text-2xs text-ink-secondary">{dependency.target}</span>}
          </Fact>
        )}
        {dependency?.name && dependency.name !== dependency.target && <Fact label={t('LabelDatabase')}>{dependency.name}</Fact>}
        {messaging && <Fact label={t('LabelDestination')}>{`${messaging.operation} · ${messaging.destination}`}</Fact>}
        {messaging?.consumerGroup && <Fact label={t('LabelConsumerGroup')}>{messaging.consumerGroup}</Fact>}
        {messaging?.messageId && (
          <Fact label={t('LabelMessageId')} mono>
            {messaging.messageId}
          </Fact>
        )}
        {http?.routeTemplate && (
          <Fact label={t('LabelRouteTemplate')} mono>
            {http.routeTemplate}
          </Fact>
        )}
        {span.memoryAllocatedBytes > 0 && <Fact label={t('ColMemory')}>{formatBytes(span.memoryAllocatedBytes)}</Fact>}
        {collections.some((count) => count > 0) && <Fact label={t('GcCollections')}>{collections.map((count) => formatNumber(count)).join(' / ')}</Fact>}
        {span.threadId > 0 && <Fact label={t('ThreadInfo')}>{[`#${span.threadId}`, span.threadName].filter(Boolean).join(' ')}</Fact>}
        <Fact label={t('SpanId')} mono>
          {span.spanId}
        </Fact>
      </dl>

      {isTimeout && <Badge tone="error">{t('Timeout')}</Badge>}
      {http?.url && <CodeBlock title={`${http.method} · ${http.statusCode || t('NoResponse')}`} code={http.url} notify={notify} />}
      {sql?.commandText && <CodeBlock title={t('SqlCommand')} code={sql.commandText} notify={notify} extra={sql.isTransaction ? <Badge>{t('InTransaction')}</Badge> : undefined} />}
      {redis?.command && <CodeBlock title={t('RedisCommand')} code={[redis.command, redis.key].filter(Boolean).join(' ')} notify={notify} />}
      {span.exception ? <ExceptionBlock exception={span.exception} notify={notify} /> : errorMessage && <CodeBlock isError title={t('StatusErr')} code={text(errorMessage)} notify={notify} />}
      {span.tags?.length > 0 && <KeyValueTable title={t('Tags')} rows={span.tags.map((tag) => [tag.key, text(tag.value)])} />}
      {span.metrics?.length > 0 && <KeyValueTable title={t('Metrics')} rows={span.metrics.map((m) => [m.name, `${formatNumber(m.value, 3)} ${m.unit ?? ''}`.trim()])} />}
      {span.baggage && Object.keys(span.baggage).length > 0 && <KeyValueTable title={t('Baggage')} rows={Object.entries(span.baggage)} />}
      {span.logs?.length > 0 && <CodeBlock title={t('Notes')} code={span.logs.join('\n')} notify={notify} />}
    </div>
  );
};
