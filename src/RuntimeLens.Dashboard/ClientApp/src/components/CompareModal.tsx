import React, { useEffect, useMemo, useState } from 'react';
import { ArrowRightLeft, X } from 'lucide-react';
import type { CompareResponse } from '../types';
import { apiGet, formatBytes, formatDuration } from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { EChart, useChartPalette } from './EChart';
import { Badge } from './UiPrimitives';

interface CompareModalProps {
  baseId: string | null;
  targetId: string | null;
  onClose: () => void;
}

export const CompareModal: React.FC<CompareModalProps> = ({ baseId, targetId, onClose }) => {
  const { t } = usePrefs();
  const palette = useChartPalette();
  const [data, setData] = useState<CompareResponse | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!baseId || !targetId) return;
    setData(null);
    setError(null);
    apiGet<CompareResponse>('/api/compare', { baseId, targetId })
      .then(setData)
      .catch((e) => setError(e instanceof Error ? e.message : 'Compare failed'));
  }, [baseId, targetId]);

  useEffect(() => {
    if (!baseId || !targetId) return;
    const onEsc = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onClose();
    };
    window.addEventListener('keydown', onEsc);
    return () => window.removeEventListener('keydown', onEsc);
  }, [baseId, targetId, onClose]);

  const chartOption = useMemo(() => {
    if (!data?.baseTrace || !data?.targetTrace) return {};
    const baseDur = Number(data.baseTrace.durationMs ?? 0);
    const targetDur = Number(data.targetTrace.durationMs ?? 0);
    const baseMemKb = Number(((data.baseTrace.memoryAllocatedBytes ?? 0) / 1024).toFixed(2));
    const targetMemKb = Number(((data.targetTrace.memoryAllocatedBytes ?? 0) / 1024).toFixed(2));

    return {
      tooltip: {
        trigger: 'axis',
        backgroundColor: palette.tooltipBg,
        borderColor: palette.tooltipBorder,
        textStyle: { color: palette.tooltipText, fontSize: 12 },
      },
      legend: {
        top: 0,
        textStyle: { color: palette.muted, fontSize: 11 },
      },
      grid: { top: 36, right: 20, bottom: 28, left: 56 },
      xAxis: {
        type: 'category',
        data: [`${t('ColDuration')} (ms)`, `${t('ColMemory')} (KB)`],
        axisLabel: { color: palette.muted, fontSize: 11 },
        axisLine: { lineStyle: { color: palette.axisLine } },
      },
      yAxis: {
        type: 'value',
        axisLabel: { color: palette.muted, fontSize: 11 },
        splitLine: { lineStyle: { color: palette.gridLine, type: 'dashed' } },
      },
      series: [
        {
          name: t('BaseTrace'),
          type: 'bar',
          barMaxWidth: 38,
          itemStyle: { color: palette.blue, borderRadius: [6, 6, 0, 0] },
          data: [Number(baseDur.toFixed(2)), baseMemKb],
        },
        {
          name: t('TargetTrace'),
          type: 'bar',
          barMaxWidth: 38,
          itemStyle: { color: palette.violet, borderRadius: [6, 6, 0, 0] },
          data: [Number(targetDur.toFixed(2)), targetMemKb],
        },
      ],
    };
  }, [data, palette, t]);

  if (!baseId || !targetId) return null;

  const cmp = data?.comparison;
  const durDelta = Number(cmp?.durationDeltaMs ?? 0);
  const durPct = Number(cmp?.durationChangePercentage ?? 0);
  const memDelta = Number(cmp?.memoryDeltaBytes ?? 0);
  const memPct = Number(cmp?.memoryChangePercentage ?? 0);
  const g0 = Number(cmp?.gen0Delta ?? 0);
  const g1 = Number(cmp?.gen1Delta ?? 0);
  const g2 = Number(cmp?.gen2Delta ?? 0);
  const exChanged = Boolean(cmp?.hasExceptionChange);

  return (
    <div className="fixed inset-0 z-[70] flex items-center justify-center p-4 bg-black/65 backdrop-blur-sm">
      <div className="fixed inset-0" onClick={onClose} />
      <div className="rl-popover-in relative z-10 w-full max-w-3xl rounded-2xl border border-borderc-strong bg-surface-1 shadow-elevated overflow-hidden">
        <div className="rl-panel-header">
          <div className="flex items-center gap-2 text-sm font-semibold">
            <ArrowRightLeft className="h-4 w-4 text-brand" />
            {t('CompareTitle')}
          </div>
          <button type="button" className="rl-btn h-8 w-8 px-0" onClick={onClose} aria-label={t('Close')}>
            <X className="h-4 w-4" />
          </button>
        </div>

        <div className="p-5 space-y-4 max-h-[82vh] overflow-y-auto">
          {error && (
            <div className="rounded-xl border border-rose-500/35 bg-rose-500/10 p-3.5 text-xs text-rose-700 dark:text-rose-300">
              {error}
            </div>
          )}
          {!data && !error && <div className="py-12 text-center text-xs text-ink-muted">{t('Loading')}</div>}
          {data && cmp && (
            <>
              <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
                <div className="rounded-xl border border-blue-500/30 bg-blue-500/5 p-3.5 text-xs space-y-1">
                  <div className="text-[10px] font-semibold uppercase tracking-wider text-blue-600 dark:text-blue-400">
                    {t('BaseTrace')}
                  </div>
                  <div className="font-mono font-semibold truncate">{data.baseTrace.operationName}</div>
                  <div className="font-mono text-ink-muted">
                    {formatDuration(data.baseTrace.durationMs)} · {formatBytes(data.baseTrace.memoryAllocatedBytes)}
                  </div>
                </div>
                <div className="rounded-xl border border-violet-500/30 bg-violet-500/5 p-3.5 text-xs space-y-1">
                  <div className="text-[10px] font-semibold uppercase tracking-wider text-violet-600 dark:text-violet-400">
                    {t('TargetTrace')}
                  </div>
                  <div className="font-mono font-semibold truncate">{data.targetTrace.operationName}</div>
                  <div className="font-mono text-ink-muted">
                    {formatDuration(data.targetTrace.durationMs)} · {formatBytes(data.targetTrace.memoryAllocatedBytes)}
                  </div>
                </div>
              </div>

              <div className="grid grid-cols-2 sm:grid-cols-4 gap-3 text-xs">
                <div className="rl-panel flex flex-col justify-between p-3.5">
                  <div className="text-[10px] font-medium uppercase tracking-wider text-ink-muted">{t('DurationDelta')}</div>
                  <div className="mt-2 font-mono text-xs font-bold">
                    <Badge tone={durDelta > 0 ? 'error' : 'ok'}>
                      {durDelta >= 0 ? '+' : ''}
                      {durDelta.toFixed(2)} ms ({durPct >= 0 ? '+' : ''}
                      {durPct.toFixed(1)}%)
                    </Badge>
                  </div>
                </div>
                <div className="rl-panel flex flex-col justify-between p-3.5">
                  <div className="text-[10px] font-medium uppercase tracking-wider text-ink-muted">{t('MemoryDelta')}</div>
                  <div className="mt-2 font-mono text-xs font-bold tabular-nums text-ink-primary">
                    {memDelta >= 0 ? '+' : ''}
                    {formatBytes(memDelta)}
                    <span className="ms-1 text-[10px] font-normal text-ink-muted">
                      ({memPct >= 0 ? '+' : ''}
                      {memPct.toFixed(1)}%)
                    </span>
                  </div>
                </div>
                <div className="rl-panel flex flex-col justify-between p-3.5">
                  <div className="text-[10px] font-medium uppercase tracking-wider text-ink-muted">{t('GcDelta')}</div>
                  <div className="mt-2 font-mono text-sm font-bold tabular-nums">
                    {g0 >= 0 ? `+${g0}` : g0} / {g1 >= 0 ? `+${g1}` : g1} / {g2 >= 0 ? `+${g2}` : g2}
                  </div>
                </div>
                <div className="rl-panel flex flex-col justify-between p-3.5">
                  <div className="text-[10px] font-medium uppercase tracking-wider text-ink-muted">{t('ExceptionChange')}</div>
                  <div className="mt-2">
                    <Badge tone={exChanged ? 'warn' : 'ok'}>
                      {exChanged ? t('Changed') : t('Unchanged')}
                    </Badge>
                  </div>
                </div>
              </div>

              <div className="rl-panel p-3">
                <EChart option={chartOption} height={230} />
              </div>
            </>
          )}
        </div>
      </div>
    </div>
  );
};
