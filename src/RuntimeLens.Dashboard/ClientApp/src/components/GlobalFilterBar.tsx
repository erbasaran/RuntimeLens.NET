import React from 'react';
import { Boxes, Layers, RotateCcw, Server } from 'lucide-react';
import type { Dimensions, GlobalFilterState } from '../types';
import { isRestrictedToServices } from '../lib/config';
import { usePrefs } from '../lib/i18n';
import { getDefaultTimeRange } from '../lib/timeRange';
import { SelectDropdown } from './SelectDropdown';
import { TimeRangePicker } from './TimeRangePicker';

interface GlobalFilterBarProps {
  filters: GlobalFilterState;
  onChange: (next: GlobalFilterState) => void;
  dimensions: Dimensions | null;
  children?: React.ReactNode;
}

type DimensionKey = 'service' | 'env' | 'instance';

/** Time range and origin of the telemetry; applies to all views. */
export const GlobalFilterBar: React.FC<GlobalFilterBarProps> = ({ filters, onChange, dimensions, children }) => {
  const { t } = usePrefs();
  const isRestricted = isRestrictedToServices();
  const services = dimensions?.services ?? [];

  const fields: Array<{ key: DimensionKey; all: string; icon: React.ReactNode; values: string[]; mono?: boolean; width: string }> = [
    { key: 'service', all: isRestricted ? t('PermittedServicesLabel') : t('AllServices'), icon: <Boxes className="h-3.5 w-3.5" />, values: services, width: 'sm:w-44 3xl:w-56' },
    { key: 'env', all: t('AllEnvs'), icon: <Layers className="h-3.5 w-3.5" />, values: dimensions?.environments ?? [], width: 'sm:w-40 3xl:w-48' },
    { key: 'instance', all: t('AllInstances'), icon: <Server className="h-3.5 w-3.5" />, values: dimensions?.instances ?? [], mono: true, width: 'sm:w-44 3xl:w-56' },
  ];

  const defaultRange = getDefaultTimeRange();
  const hasFilters = fields.some(({ key }) => filters[key]) || filters.range !== defaultRange;
  const reset = () => onChange({ range: defaultRange, from: '', to: '', service: '', env: '', instance: '' });

  return (
    <div className="z-20 border-b border-borderc-subtle bg-surface-1 lg:sticky lg:top-14">
      <div className="flex w-full flex-wrap items-center gap-2 px-4 py-2 lg:px-6">
        <div className="grid w-full grid-cols-3 gap-2 sm:flex sm:w-auto">
          {fields.map(({ key, all, icon, values, mono, width }) => (
            <SelectDropdown
              key={key}
              clearable
              activeHighlight
              mono={mono && Boolean(filters[key])}
              value={filters[key]}
              options={[{ value: '', label: all }, ...values.map((value) => ({ value, label: value }))]}
              onChange={(value) => onChange({ ...filters, [key]: value })}
              icon={icon}
              ariaLabel={all}
              minMenuWidth={220}
              className={`w-full ${width}`}
            />
          ))}
        </div>
        <button
          type="button"
          onClick={reset}
          disabled={!hasFilters}
          title={t('ResetFilters')}
          aria-label={t('ResetFilters')}
          className="hidden h-8 w-8 items-center justify-center rounded-lg text-ink-muted transition-colors hover:bg-surface-2 hover:text-ink-primary disabled:invisible sm:inline-flex"
        >
          <RotateCcw className="h-3.5 w-3.5" />
        </button>
        <div className="ms-auto flex min-w-0 items-center gap-2 max-sm:w-full max-sm:justify-between">
          <TimeRangePicker filters={filters} onChange={onChange} />
          {children}
        </div>
      </div>
    </div>
  );
};
