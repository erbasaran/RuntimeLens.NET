import React, { useMemo, useState } from 'react';
import { ArrowDown, ArrowUp } from 'lucide-react';
import type { OperationStats } from '../types';
import { formatBytes, formatDuration, formatNumber, formatPercent, formatRate } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { CategoryBadge, ErrorRate, MeterBar } from './UiPrimitives';

export interface SortState<K extends string> {
  key: K;
  descending: boolean;
}

/** Column header that sorts by its column; a second click turns the order around. */
export function SortHeader<K extends string>({ id, label, sort, onSort, align, title }: { id: K; label: string; sort: SortState<K>; onSort: (sort: SortState<K>) => void; align?: 'end'; title?: string }) {
  const isActive = sort.key === id;
  const Icon = sort.descending ? ArrowDown : ArrowUp;
  return (
    <th className={align === 'end' ? 'text-end' : ''} aria-sort={isActive ? (sort.descending ? 'descending' : 'ascending') : 'none'}>
      <button type="button" title={title} onClick={() => onSort({ key: id, descending: isActive ? !sort.descending : true })} className={`inline-flex items-center gap-1 rounded font-semibold hover:text-ink-primary ${isActive ? 'text-ink-primary' : ''}`}>
        {label}
        <Icon className={`h-3 w-3 ${isActive ? '' : 'invisible'}`} aria-hidden />
      </button>
    </th>
  );
}

type OperationKey = 'operationName' | 'count' | 'avgLatencyMs' | 'p50LatencyMs' | 'maxLatencyMs' | 'avgMemoryBytes' | 'p95LatencyMs' | 'p99LatencyMs' | 'errorRatePercent' | 'impactPercent';

export function sortBy<T>(items: T[], { key, descending }: SortState<string>): T[] {
  const direction = descending ? -1 : 1;
  const read = (item: T) => (item as Record<string, unknown>)[key];
  return [...items].sort((a, b) => {
    const [x, y] = [read(a), read(b)];
    return direction * (typeof x === 'number' && typeof y === 'number' ? x - y : String(x ?? '').localeCompare(String(y ?? '')));
  });
}

interface OperationTableProps {
  operations: OperationStats[];
  onSelect: (operation: OperationStats) => void;
  showCategory?: boolean;
  showService?: boolean;
  /** Adds the median, the maximum, and the allocated memory. */
  detailed?: boolean;
  initialSort?: OperationKey;
}

export const OperationTable: React.FC<OperationTableProps> = ({ operations, onSelect, showCategory = true, showService = true, detailed = false, initialSort = 'impactPercent' }) => {
  const { t } = usePrefs();
  const [sort, setSort] = useState<SortState<OperationKey>>({ key: initialSort, descending: true });
  const sorted = useMemo(() => sortBy(operations, sort), [operations, sort]);
  const header = (id: OperationKey, label: string, align?: 'end', title?: string) => <SortHeader id={id} label={label} align={align} title={title} sort={sort} onSort={setSort} />;

  return (
    <div className="overflow-x-auto">
      <table className="rl-table">
        <thead>
          <tr>
            {header('operationName', t('ColOperation'))}
            {showCategory && <th>{t('ColCategory')}</th>}
            {header('count', t('Calls'), 'end')}
            {header('avgLatencyMs', t('AvgShort'), 'end', t('AvgLatency'))}
            {detailed && header('p50LatencyMs', 'P50', 'end')}
            {header('p95LatencyMs', 'P95', 'end', t('P95Latency'))}
            {header('p99LatencyMs', 'P99', 'end', t('P99Latency'))}
            {detailed && header('maxLatencyMs', t('MaxShort'), 'end')}
            {header('errorRatePercent', t('ErrorRate'), 'end')}
            {detailed && header('avgMemoryBytes', t('ColMemory'), 'end', t('AvgMemoryHint'))}
            {header('impactPercent', t('Impact'), undefined, t('ImpactHint'))}
          </tr>
        </thead>
        <tbody>
          {sorted.map((op) => (
            <tr key={`${op.serviceName}|${op.category}|${op.kind}|${op.operationName}`} className="cursor-pointer" onClick={() => onSelect(op)}>
              <td className="w-full max-w-0 min-w-56 3xl:w-[36%]">
                <button type="button" className="block w-full truncate text-start font-mono text-xs font-medium" title={op.operationName}>
                  {op.operationName}
                </button>
                {showService && op.serviceName && <div className="mt-0.5 truncate text-2xs text-ink-muted">{op.serviceName}</div>}
              </td>
              {showCategory && (
                <td>
                  <CategoryBadge category={op.category} />
                </td>
              )}
              <td className="text-end whitespace-nowrap tabular-nums">
                {formatNumber(op.count)}
                <div className="text-2xs text-ink-muted">{formatRate(op.rps)}</div>
              </td>
              <td className="text-end whitespace-nowrap tabular-nums">{formatDuration(op.avgLatencyMs)}</td>
              {detailed && <td className="text-end whitespace-nowrap tabular-nums">{formatDuration(op.p50LatencyMs)}</td>}
              <td className="text-end font-semibold whitespace-nowrap tabular-nums">{formatDuration(op.p95LatencyMs)}</td>
              <td className="text-end whitespace-nowrap tabular-nums">{formatDuration(op.p99LatencyMs)}</td>
              {detailed && <td className="text-end whitespace-nowrap tabular-nums">{formatDuration(op.maxLatencyMs)}</td>}
              <td className="text-end tabular-nums">
                <ErrorRate percent={op.errorRatePercent} />
              </td>
              {detailed && <td className="text-end whitespace-nowrap text-ink-secondary tabular-nums">{op.avgMemoryBytes > 0 ? formatBytes(op.avgMemoryBytes) : '—'}</td>}
              <td className="min-w-28">
                <div className="flex items-center gap-2">
                  <MeterBar percent={op.impactPercent} className="min-w-12 flex-1" />
                  <span className="w-11 text-end text-2xs text-ink-secondary tabular-nums">{formatPercent(op.impactPercent)}</span>
                </div>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
};
