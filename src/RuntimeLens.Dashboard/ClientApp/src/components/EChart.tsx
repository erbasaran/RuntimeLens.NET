import React, { useEffect, useRef } from 'react';
import * as echarts from 'echarts/core';
import { BarChart, GaugeChart, HeatmapChart, LineChart, PieChart } from 'echarts/charts';
import {
  BrushComponent,
  GridComponent,
  MarkLineComponent,
  TitleComponent,
  TooltipComponent,
  VisualMapComponent,
} from 'echarts/components';
import { CanvasRenderer } from 'echarts/renderers';
import type { ECElementEvent, EChartsCoreOption } from 'echarts/core';
import { text } from '../lib/format';
import { usePrefs } from '../lib/i18n';
import { useViewport } from '../lib/viewport';

echarts.use([
  LineChart, BarChart, PieChart, GaugeChart, HeatmapChart,
  GridComponent, TooltipComponent, TitleComponent, VisualMapComponent, MarkLineComponent, BrushComponent,
  CanvasRenderer,
]);

export interface ChartPalette {
  isDark: boolean;
  surface: string;
  text: string;
  muted: string;
  gridLine: string;
  axisLine: string;
  /** Categorical colors in fixed order, checked for color vision deficiencies on the panel surface. */
  series: string[];
  ok: string;
  warn: string;
  crit: string;
  /** Light to dark steps of one hue for magnitudes. */
  sequential: string[];
  fontFamily: string;
  /** Factor for text and lines; more than 1 on very wide screens. */
  scale: number;
}

const FONT = "Inter, 'Segoe UI', system-ui, sans-serif";

const DARK: ChartPalette = {
  isDark: true,
  surface: '#12161f',
  text: '#eef1f6',
  muted: '#a5afc0',
  gridLine: 'rgba(148,163,184,0.12)',
  axisLine: 'rgba(148,163,184,0.28)',
  series: ['#338ced', '#e76624', '#00a888', '#d28e05', '#e24d8b', '#0aac23', '#9887ef', '#eb6263'],
  ok: '#0aac23',
  warn: '#fbb315',
  crit: '#e5484d',
  sequential: ['#1a1f2b', '#0f4a96', '#1b64be', '#338ced', '#84b9f3'],
  fontFamily: FONT,
  scale: 1,
};

const LIGHT: ChartPalette = {
  isDark: false,
  surface: '#ffffff',
  text: '#141a26',
  muted: '#667085',
  gridLine: 'rgba(15,23,42,0.08)',
  axisLine: 'rgba(15,23,42,0.22)',
  series: ['#257de0', '#f47230', '#00b894', '#f2a600', '#ee7fac', '#008a17', '#6a4ce2', '#ec4647'],
  ok: '#0aac23',
  warn: '#e79a00',
  crit: '#dc3c3d',
  sequential: ['#f3f5f8', '#cce3fd', '#84b9f3', '#338ced', '#1757ac'],
  fontFamily: FONT,
  scale: 1,
};

const palettes = new Map<string, ChartPalette>();

export function useChartPalette(): ChartPalette {
  const { theme } = usePrefs();
  const { scale } = useViewport();
  const key = `${theme}|${scale}`;
  let palette = palettes.get(key);
  if (!palette) palettes.set(key, (palette = { ...(theme === 'dark' ? DARK : LIGHT), scale }));
  return palette;
}

/** Tooltips are HTML, and names in them come from telemetry. */
export const escapeHtml = (value: unknown): string =>
  text(value).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c] ?? c);

export interface TooltipRow {
  label: string;
  value: string;
  color?: string;
}

export function tooltipHtml(title: string, rows: TooltipRow[], { total, note }: { total?: TooltipRow; note?: string } = {}): string {
  const toRow = ({ label, value, color }: TooltipRow, style = '') =>
    `<div style="display:flex;align-items:center;gap:8px;margin-top:5px;${style}">${
      color ? `<span style="width:10px;height:3px;border-radius:2px;flex:none;background:${color}"></span>` : ''
    }<span style="opacity:.78">${escapeHtml(label)}</span><strong style="margin-inline-start:auto;padding-inline-start:20px;font-weight:600;font-variant-numeric:tabular-nums;white-space:nowrap">${escapeHtml(value)}</strong></div>`;
  return `<div style="min-width:150px;max-width:380px;white-space:normal;word-break:break-word"><div style="font-size:.92em;opacity:.78;font-variant-numeric:tabular-nums">${escapeHtml(title)}</div>${rows.map((row) => toRow(row)).join('')}${
    total ? toRow(total, 'padding-top:5px;border-top:1px solid var(--border-subtle)') : ''
  }${note ? `<div style="margin-top:6px;font-size:.92em;opacity:.7">${escapeHtml(note)}</div>` : ''}</div>`;
}

export const getTooltipStyle = (palette: ChartPalette) => ({
  backgroundColor: palette.isDark ? '#1a1f2b' : '#ffffff',
  borderColor: palette.axisLine,
  borderWidth: 1,
  padding: [9, 12],
  textStyle: { color: palette.text, fontSize: 12 * palette.scale, fontFamily: palette.fontFamily },
  extraCssText: 'border-radius:10px;box-shadow:0 12px 32px -10px rgba(0,0,0,.45);z-index:60;',
  transitionDuration: 0.12,
  confine: true,
});

export const getAxisStyle = (palette: ChartPalette) => ({
  axisLabel: { color: palette.muted, fontSize: 11 * palette.scale, fontFamily: palette.fontFamily, hideOverlap: true, margin: 10 },
  axisLine: { lineStyle: { color: palette.axisLine } },
  axisTick: { show: false },
  splitLine: { lineStyle: { color: palette.gridLine } },
});

interface EChartProps {
  option: EChartsCoreOption;
  height?: number | string;
  className?: string;
  label?: string;
  /** Charts of the same group show their crosshair together. */
  group?: string;
  onClick?: (params: ECElementEvent) => void;
  onSelectRange?: (from: number, to: number) => void;
}

export const EChart: React.FC<EChartProps> = ({ option, height = 260, className = '', label, group, onClick, onSelectRange }) => {
  const container = useRef<HTMLDivElement | null>(null);
  const instance = useRef<echarts.ECharts | null>(null);
  const handlers = useRef({ onClick, onSelectRange });
  handlers.current = { onClick, onSelectRange };
  const isSelectable = Boolean(onSelectRange);

  useEffect(() => {
    if (!container.current) return;
    const chart = echarts.init(container.current, undefined, { renderer: 'canvas' });
    instance.current = chart;
    chart.on('click', (params) => handlers.current.onClick?.(params as ECElementEvent));
    chart.on('brushEnd', (event) => {
      const range = (event as { areas?: Array<{ coordRange?: number[] }> }).areas?.[0]?.coordRange;
      chart.dispatchAction({ type: 'brush', areas: [] });
      if (range && range[1] > range[0]) handlers.current.onSelectRange?.(range[0], range[1]);
    });

    let frame = 0;
    const observer = new ResizeObserver(() => {
      cancelAnimationFrame(frame);
      frame = requestAnimationFrame(() => {
        if (!chart.isDisposed()) chart.resize();
      });
    });
    observer.observe(container.current);

    return () => {
      cancelAnimationFrame(frame);
      observer.disconnect();
      chart.dispose();
      instance.current = null;
    };
  }, []);

  useEffect(() => {
    const chart = instance.current;
    if (!chart) return;
    if (group) {
      chart.group = group;
      echarts.connect(group);
    }
    chart.setOption({ animationDuration: 250, animationDurationUpdate: 0, ...option }, { notMerge: true });
    if (isSelectable) {
      chart.dispatchAction({ type: 'takeGlobalCursor', key: 'brush', brushOption: { brushType: 'lineX', brushMode: 'single' } });
    }
  }, [option, group, isSelectable]);

  return (
    <div
      ref={container}
      role="img"
      aria-label={label}
      dir="ltr"
      style={{ height: typeof height === 'number' ? `${height}px` : height }}
      className={`w-full min-w-0 ${className}`}
    />
  );
};

