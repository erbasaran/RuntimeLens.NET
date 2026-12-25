import React, { useState } from 'react';
import { ChevronDown, GitBranch, ShieldCheck } from 'lucide-react';
import type { ExceptionsResponse } from '../types';
import { useChartPalette } from '../components/EChart';
import { ChartPanel, useSeriesPoints } from '../components/SeriesCharts';
import { CodeBlock } from '../components/SpanDetails';
import { TimeSeriesChart } from '../components/TimeSeriesChart';
import { Badge, EmptyState, FilterChip, Panel, QueryView } from '../components/UiPrimitives';
import { formatNumber, formatRelativeTime, formatTimestamp } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { globalFilterParams } from '../lib/timeRange';
import { useQuery } from '../lib/useQuery';
import type { ViewProps } from './viewProps';

const shortName = (type: string): string => type.slice(type.lastIndexOf('.') + 1);

export const ExceptionsView: React.FC<ViewProps> = ({ filters, refreshKey, params, setParams, inspect, notify, selectRange }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const query = useQuery<ExceptionsResponse>('/api/exceptions', { ...globalFilterParams(filters), points: useSeriesPoints() }, refreshKey);
  const [expanded, setExpanded] = useState('');
  const selected = params.type ?? '';

  return (
    <QueryView query={query}>
      {(data) => {
        if (data.groups.length === 0) {
          return (
            <section className="rl-panel">
              <EmptyState icon={<ShieldCheck className="h-5 w-5" />} title={t('NoExceptions')} subtitle={t('NoExceptionsHint')} />
            </section>
          );
        }
        const occurrences = data.occurrences.filter((o) => !selected || o.type === selected);
        return (
          <div className="space-y-4 lg:space-y-5">
            <ChartPanel title={t('ErrorsOverTime')} subtitle={t('ExceptionTotal', { count: formatNumber(data.totalExceptions) })} isEmpty={!data.series.points.some((p) => p.errorCount > 0)} isStale={query.isStale} height={180}>
              {(height) => (
                <TimeSeriesChart
                  isBucketed
                  height={height}
                  stepSeconds={data.series.stepSeconds}
                  label={t('ErrorsOverTime')}
                  format={(value) => formatNumber(value)}
                  onSelectRange={selectRange}
                  series={[{ name: t('Errors'), color: palette.crit, type: 'bar', data: data.series.points.map((p) => [new Date(p.timestampUtc).getTime(), p.errorCount]) }]}
                />
              )}
            </ChartPanel>

            <Panel title={t('ExceptionGroups')} isStale={query.isStale}>
              <div className="overflow-x-auto">
                <table className="rl-table">
                  <thead>
                    <tr>
                      <th>{t('ExceptionType')}</th>
                      <th>{t('AffectedOperations')}</th>
                      <th>{t('LabelService')}</th>
                      <th className="text-end">{t('LastSeen')}</th>
                      <th className="text-end">{t('Count')}</th>
                      <th className="w-10" />
                    </tr>
                  </thead>
                  <tbody>
                    {data.groups.map((group) => (
                      <tr key={group.exceptionType} className={`cursor-pointer ${selected === group.exceptionType ? 'bg-brand-soft' : ''}`} onClick={() => setParams({ type: selected === group.exceptionType ? '' : group.exceptionType })}>
                        <td className="w-1/2 max-w-0 min-w-64">
                          <button type="button" className="block w-full truncate text-start font-mono text-xs font-semibold text-crit-ink" title={group.exceptionType}>
                            {shortName(group.exceptionType)}
                          </button>
                          <div className="mt-0.5 truncate text-2xs text-ink-secondary" title={group.latestMessage}>
                            {group.latestMessage || group.exceptionType}
                          </div>
                        </td>
                        <td className="w-1/4 max-w-0 min-w-40 truncate font-mono text-2xs text-ink-secondary" title={group.affectedEndpoints.join('\n')}>
                          {group.affectedEndpoints.join(', ')}
                        </td>
                        <td className="max-w-44 truncate text-ink-secondary">{group.services.join(', ')}</td>
                        <td className="text-end whitespace-nowrap text-ink-secondary" title={formatTimestamp(group.lastSeenUtc)}>
                          {formatRelativeTime(group.lastSeenUtc)}
                        </td>
                        <td className="text-end font-semibold tabular-nums">{formatNumber(group.count)}</td>
                        <td onClick={(event) => event.stopPropagation()}>
                          {group.latestSpanId && (
                            <button type="button" onClick={() => inspect(group.latestSpanId)} title={t('ViewTrace')} aria-label={t('ViewTrace')} className="rl-btn h-7 w-7 px-0 text-brand">
                              <GitBranch className="h-3.5 w-3.5" />
                            </button>
                          )}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </Panel>

            <Panel
              title={t('RecentOccurrences')}
              isStale={query.isStale}
              actions={
                selected && (
                  <FilterChip active onClick={() => setParams({ type: '' })}>
                    {shortName(selected)} ×
                  </FilterChip>
                )
              }
            >
              {occurrences.length === 0 && <div className="py-10 text-center text-xs text-ink-muted">{t('OccurrencesExpired')}</div>}
              <ul className="divide-y divide-borderc-subtle">
                {occurrences.map((item) => {
                  const isExpanded = expanded === item.spanId;
                  return (
                    <li key={`${item.spanId}|${item.type}`} className="px-4 py-3">
                      <div className="flex items-start gap-3">
                        <button type="button" aria-expanded={isExpanded} disabled={!item.stackTrace} onClick={() => setExpanded(isExpanded ? '' : item.spanId)} className="flex min-w-0 flex-1 items-start gap-2 text-start">
                          <ChevronDown className={`mt-0.5 h-3.5 w-3.5 shrink-0 text-ink-muted transition-transform ${isExpanded ? '' : '-rotate-90 rtl:rotate-90'} ${item.stackTrace ? '' : 'invisible'}`} aria-hidden />
                          <span className="min-w-0">
                            <span className="flex flex-wrap items-center gap-2">
                              <Badge tone="error">{shortName(item.type)}</Badge>
                              <span className="min-w-0 truncate font-mono text-2xs text-ink-secondary">{item.operationName}</span>
                            </span>
                            <span className="mt-1 block text-xs break-words text-ink-primary">{item.message}</span>
                            <span className="mt-0.5 block text-2xs text-ink-muted">
                              {item.serviceName} · {formatTimestamp(item.timestampUtc)}
                            </span>
                          </span>
                        </button>
                        <button type="button" onClick={() => inspect(item.spanId)} title={t('ViewTrace')} aria-label={t('ViewTrace')} className="rl-btn h-7 w-7 px-0 text-brand">
                          <GitBranch className="h-3.5 w-3.5" />
                        </button>
                      </div>
                      {isExpanded && item.stackTrace && (
                        <div className="mt-2">
                          <CodeBlock isError title={t('StackTrace')} code={item.stackTrace} notify={notify} />
                        </div>
                      )}
                    </li>
                  );
                })}
              </ul>
            </Panel>
          </div>
        );
      }}
    </QueryView>
  );
};
