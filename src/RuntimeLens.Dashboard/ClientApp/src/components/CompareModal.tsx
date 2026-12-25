import React from 'react';
import { ArrowRightLeft } from 'lucide-react';
import type { CompareResponse, CompareSide } from '../types';
import { formatBytes, formatDuration, formatNumber, formatPercent, formatTimestamp } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { useQuery } from '../lib/useQuery';
import { Badge, QueryView, SlideOverDrawer } from './UiPrimitives';

const signed = (value: number, format: (value: number) => string): string => (value === 0 ? '±0' : `${value > 0 ? '+' : '−'}${format(Math.abs(value))}`);

interface CompareModalProps {
  pair: [string, string] | null;
  onClose: () => void;
  onInspect: (spanId: string) => void;
}

export const CompareModal: React.FC<CompareModalProps> = ({ pair, onClose, onInspect }) => {
  const { t } = usePrefs();
  const query = useQuery<CompareResponse>(pair ? '/api/compare' : null, { baseId: pair?.[0], targetId: pair?.[1] });

  return (
    <SlideOverDrawer open={pair !== null} onClose={onClose} size="lg" icon={<ArrowRightLeft className="h-4 w-4" />} title={t('CompareTitle')}>
      <QueryView query={{ ...query, data: query.isStale ? null : query.data }} compact>
        {({ comparison, baseTrace, targetTrace }) => {
          const collections = (side: CompareSide) => [side.gen0Collections, side.gen1Collections, side.gen2Collections].map((n) => formatNumber(n)).join(' / ');
          const collectionDelta = comparison.gen0Delta + comparison.gen1Delta + comparison.gen2Delta;
          const status = (side: CompareSide) => <Badge tone={side.hasError ? 'error' : 'ok'}>{t(side.hasError ? 'StatusErr' : 'StatusOk')}</Badge>;
          const rows: Array<{ label: string; base: React.ReactNode; target: React.ReactNode; delta: string; percent?: number; change: number }> = [
            { label: t('ColDuration'), base: formatDuration(baseTrace.durationMs), target: formatDuration(targetTrace.durationMs), delta: signed(comparison.durationDeltaMs, formatDuration), percent: comparison.durationChangePercentage, change: comparison.durationDeltaMs },
            { label: t('ColMemory'), base: formatBytes(baseTrace.memoryAllocatedBytes), target: formatBytes(targetTrace.memoryAllocatedBytes), delta: signed(comparison.memoryDeltaBytes, formatBytes), percent: comparison.memoryChangePercentage, change: comparison.memoryDeltaBytes },
            { label: t('GcCollections'), base: collections(baseTrace), target: collections(targetTrace), delta: signed(collectionDelta, (n) => formatNumber(n)), change: collectionDelta },
            { label: t('ColStatus'), base: status(baseTrace), target: status(targetTrace), delta: t(comparison.hasExceptionChange ? 'Changed' : 'Unchanged'), change: Number(targetTrace.hasError) - Number(baseTrace.hasError) },
          ];
          return (
            <div className="rl-panel overflow-x-auto">
              <table className="rl-table table-fixed">
                <thead>
                  <tr>
                    <th className="w-28" />
                    <SideHeader label={t('BaseTrace')} side={baseTrace} onInspect={onInspect} />
                    <SideHeader label={t('TargetTrace')} side={targetTrace} onInspect={onInspect} />
                    <th className="w-32 text-end">{t('Difference')}</th>
                  </tr>
                </thead>
                <tbody>
                  {rows.map((row) => (
                    <tr key={row.label}>
                      <td className="text-ink-secondary">{row.label}</td>
                      <td className="tabular-nums">{row.base}</td>
                      <td className="tabular-nums">{row.target}</td>
                      <td className={`text-end font-semibold tabular-nums ${row.change > 0 ? 'text-crit-ink' : row.change < 0 ? 'text-ok-ink' : 'text-ink-muted'}`}>
                        {row.delta}
                        {row.percent !== undefined && row.change !== 0 && <div className="text-2xs font-normal">{signed(row.percent, (p) => formatPercent(p))}</div>}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          );
        }}
      </QueryView>
    </SlideOverDrawer>
  );
};

const SideHeader: React.FC<{ label: string; side: CompareSide; onInspect: (spanId: string) => void }> = ({ label, side, onInspect }) => (
  <th className="align-top">
    <span className="block">{label}</span>
    <button type="button" onClick={() => onInspect(side.spanId)} className="mt-0.5 block w-full truncate text-start font-mono text-2xs font-medium text-brand hover:underline" title={side.operationName}>
      {side.operationName}
    </button>
    <span className="block truncate text-2xs font-normal">{formatTimestamp(side.startTimestampUtc)}</span>
  </th>
);
