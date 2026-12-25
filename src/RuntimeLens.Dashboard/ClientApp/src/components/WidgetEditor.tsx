import React, { useEffect, useState } from 'react';
import { LayoutGrid } from 'lucide-react';
import type { DashboardWidget, MetricsResponse, WidgetDataSource, WidgetType } from '../types';
import { usePrefs } from '../lib/i18n';
import { getCategoryLabel } from '../lib/telemetry';
import { useQuery } from '../lib/useQuery';
import { getSourceLabel, getTitle, getWidgetTypeLabel, WIDGET_CATEGORIES, WIDGET_SOURCES, WIDGET_WIDTHS } from '../lib/widgets';
import { FieldGroup } from './FormFields';
import { SelectDropdown } from './SelectDropdown';
import { SlideOverDrawer } from './UiPrimitives';

const NumberField: React.FC<{ label: string; value: number | null | undefined; onChange: (value: number | null) => void; min?: number; max?: number }> = ({ label, value, onChange, min, max }) => (
  <FieldGroup label={label}>
    <input
      type="number"
      aria-label={label}
      min={min}
      max={max}
      value={value ?? ''}
      onChange={(event) => onChange(event.target.value === '' ? null : Number(event.target.value))}
      className="rl-input w-full"
    />
  </FieldGroup>
);

/** Asks for the data first and then offers the forms that suit it, so no combination ends in an empty chart. */
export const WidgetEditor: React.FC<{ widget: DashboardWidget | null; isNew: boolean; onSave: (widget: DashboardWidget) => void; onClose: () => void }> = ({ widget, isNew, onSave, onClose }) => {
  const { t } = usePrefs();
  const [draft, setDraft] = useState<DashboardWidget | null>(widget);
  useEffect(() => setDraft(widget && { ...widget, title: getTitle(widget.title, t) }), [widget]);

  const isMetric = draft?.dataSource === 'CustomMetricSeries';
  const metrics = useQuery<MetricsResponse>(isMetric ? '/api/metrics' : null, { range: '24h' });
  if (!draft) return null;

  const change = (patch: Partial<DashboardWidget>) => setDraft({ ...draft, ...patch });
  const source = WIDGET_SOURCES[draft.dataSource];
  const types = source.types.includes(draft.type) ? source.types : [draft.type, ...source.types];
  const hasThresholds = draft.type === 'Gauge' || draft.type === 'KpiCard';

  const selectSource = (dataSource: WidgetDataSource) => {
    const next = WIDGET_SOURCES[dataSource];
    // A title the user wrote stays; the suggested one follows the data.
    const isSuggested = !draft.title.trim() || draft.title === getSourceLabel(draft.dataSource, t);
    change({
      dataSource,
      type: next.types.includes(draft.type) ? draft.type : next.types[0],
      title: isSuggested ? getSourceLabel(dataSource, t) : draft.title,
      category: next.hasCategory ? draft.category : '',
    });
  };

  return (
    <SlideOverDrawer
      open
      onClose={onClose}
      icon={<LayoutGrid className="h-4 w-4" />}
      title={t(isNew ? 'AddWidget' : 'EditWidget')}
      footer={
        <div className="flex justify-end gap-2">
          <button type="button" className="rl-btn" onClick={onClose}>
            {t('Cancel')}
          </button>
          <button type="button" className="rl-btn-primary" onClick={() => onSave({ ...draft, title: draft.title.trim() || getSourceLabel(draft.dataSource, t) })}>
            {t('Apply')}
          </button>
        </div>
      }
    >
      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
        <FieldGroup label={t('DataSource')}>
          <SelectDropdown
            searchable
            value={draft.dataSource}
            onChange={(value) => selectSource(value as WidgetDataSource)}
            options={(Object.keys(WIDGET_SOURCES) as WidgetDataSource[]).map((id) => ({ value: id, label: getSourceLabel(id, t) }))}
            ariaLabel={t('DataSource')}
            className="w-full"
            minMenuWidth={280}
          />
        </FieldGroup>
        <FieldGroup label={t('WidgetType')}>
          <SelectDropdown
            value={draft.type}
            onChange={(type) => change({ type: type as WidgetType })}
            options={types.map((id) => ({ value: id, label: getWidgetTypeLabel(id, t) }))}
            ariaLabel={t('WidgetType')}
            className="w-full"
          />
        </FieldGroup>
        <FieldGroup label={t('WidgetTitle')} className="sm:col-span-2">
          <input type="text" aria-label={t('WidgetTitle')} maxLength={120} value={draft.title} onChange={(event) => change({ title: event.target.value })} className="rl-input w-full" />
        </FieldGroup>
        {isMetric && (
          <FieldGroup label={t('MetricNameLabel')} hint={metrics.data?.names.length === 0 ? t('NoMetricsRecordedHint') : undefined} className="sm:col-span-2">
            <SelectDropdown
              searchable
              mono
              value={draft.metricName ?? ''}
              onChange={(metricName) => change({ metricName })}
              options={(metrics.data?.names ?? []).map((name) => ({ value: name, label: name }))}
              ariaLabel={t('MetricNameLabel')}
              className="w-full"
              minMenuWidth={320}
            />
          </FieldGroup>
        )}
        {source.hasCategory && (
          <FieldGroup label={t('ColCategory')} className="sm:col-span-2">
            <SelectDropdown
              value={draft.category ?? ''}
              onChange={(category) => change({ category })}
              options={[{ value: '', label: t('IncomingRequests') }, ...WIDGET_CATEGORIES.map((id) => ({ value: id, label: getCategoryLabel(id, t) }))]}
              ariaLabel={t('ColCategory')}
              className="w-full"
            />
          </FieldGroup>
        )}
        <FieldGroup label={t('WidthCols')}>
          <SelectDropdown value={String(draft.w)} onChange={(w) => change({ w: Number(w) })} options={WIDGET_WIDTHS.map((n) => ({ value: String(n), label: `${n} / 12` }))} ariaLabel={t('WidthCols')} className="w-full" />
        </FieldGroup>
        <FieldGroup label={t('HeightRows')}>
          <SelectDropdown value={String(draft.h)} onChange={(h) => change({ h: Number(h) })} options={[1, 2, 3, 4].map((n) => ({ value: String(n), label: String(n) }))} ariaLabel={t('HeightRows')} className="w-full" />
        </FieldGroup>
        {source.hasLimit && <NumberField label={t('LimitLabel')} min={1} max={100} value={draft.limit ?? 10} onChange={(limit) => change({ limit: Math.min(100, Math.max(1, limit ?? 10)) })} />}
        {hasThresholds && (
          <>
            <NumberField label={t('WarningThreshold')} value={draft.warningThreshold} onChange={(warningThreshold) => change({ warningThreshold })} />
            <NumberField label={t('CriticalThreshold')} value={draft.criticalThreshold} onChange={(criticalThreshold) => change({ criticalThreshold })} />
          </>
        )}
      </div>
    </SlideOverDrawer>
  );
};
