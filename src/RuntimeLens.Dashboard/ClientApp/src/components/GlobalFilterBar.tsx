import React, { useMemo } from 'react';
import { Boxes, Cpu, Filter, Layers, RotateCcw, Server, X } from 'lucide-react';
import type { CurrentUserInfo, GlobalFilterState, OverviewResponse } from '../types';
import { formatBytes, getDefaultTimeRange } from '../lib/api';
import { usePrefs } from '../lib/i18n';
import { SelectDropdown } from './SelectDropdown';

interface GlobalFilterBarProps {
  filters: GlobalFilterState;
  onChangeFilters: (next: GlobalFilterState) => void;
  overview: OverviewResponse | null;
  currentUser?: CurrentUserInfo | null;
}

export const GlobalFilterBar: React.FC<GlobalFilterBarProps> = ({
  filters,
  onChangeFilters,
  overview,
  currentUser,
}) => {
  const { t } = usePrefs();
  const dims = overview?.dimensions ?? { services: [], environments: [], instances: [] };
  const isServiceRestricted = Boolean(
    currentUser && !currentUser.isRoot && currentUser.allServicesAccess === false
  );
  const permittedServices = useMemo(() => {
    if (isServiceRestricted && currentUser?.allowedServices && currentUser.allowedServices.length > 0) {
      return currentUser.allowedServices;
    }
    return dims.services;
  }, [isServiceRestricted, currentUser?.allowedServices, dims.services]);

  const serviceOptions = useMemo(() => {
    if (isServiceRestricted && permittedServices.length === 1) {
      return [{ value: '', label: permittedServices[0] }];
    }
    return [
      {
        value: '',
        label: isServiceRestricted
          ? `${t('PermittedServicesLabel')} (${permittedServices.length})`
          : t('AllServices'),
      },
      ...permittedServices.map((s) => ({ value: s, label: s })),
    ];
  }, [isServiceRestricted, permittedServices, t]);

  const envOptions = useMemo(
    () => [
      { value: '', label: t('AllEnvs') },
      ...dims.environments.map((e) => ({ value: e, label: e })),
    ],
    [dims.environments, t]
  );

  const instanceOptions = useMemo(
    () => [
      { value: '', label: t('AllInstances') },
      ...dims.instances.map((i) => ({ value: i, label: i })),
    ],
    [dims.instances, t]
  );

  const activeChips: Array<{ label: string; onRemove: () => void }> = [];
  if (filters.service) {
    activeChips.push({
      label: `Service: ${filters.service}`,
      onRemove: () => onChangeFilters({ ...filters, service: '' }),
    });
  }
  if (filters.env) {
    activeChips.push({
      label: `Env: ${filters.env}`,
      onRemove: () => onChangeFilters({ ...filters, env: '' }),
    });
  }
  if (filters.instance) {
    activeChips.push({
      label: `Instance: ${filters.instance}`,
      onRemove: () => onChangeFilters({ ...filters, instance: '' }),
    });
  }

  const defaultRange = getDefaultTimeRange();
  if (filters.range === 'custom' && (filters.from || filters.to)) {
    activeChips.push({
      label: `${t('AbsoluteRange')}: ${filters.from || '…'} → ${filters.to || '…'}`,
      onRemove: () => onChangeFilters({ ...filters, range: defaultRange, from: '', to: '' }),
    });
  }

  const hasFilters = activeChips.length > 0 || filters.range !== defaultRange;

  return (
    <div className="border-b border-borderc-subtle bg-surface-1/60">
      <div className="mx-auto flex w-full max-w-[1920px] flex-wrap items-center justify-between gap-2 px-4 py-2 lg:px-5">
        {/* Searchable Multi-Facet Dropdowns */}
        <div className="flex flex-wrap items-center gap-2">
          <span className="inline-flex h-7 items-center gap-1.5 text-[11px] font-semibold uppercase tracking-wider text-ink-muted whitespace-nowrap">
            <Filter className="h-3 w-3 text-brand" />
            {t('Filters')}
          </span>

          <SelectDropdown
            size="sm"
            searchable
            clearable
            activeHighlight
            value={filters.service}
            options={serviceOptions}
            onChange={(v) => onChangeFilters({ ...filters, service: v })}
            icon={<Boxes className="h-3.5 w-3.5" />}
            ariaLabel={t('AllServices')}
            minMenuWidth={210}
            className="min-w-[144px]"
          />

          <SelectDropdown
            size="sm"
            searchable
            clearable
            activeHighlight
            value={filters.env}
            options={envOptions}
            onChange={(v) => onChangeFilters({ ...filters, env: v })}
            icon={<Layers className="h-3.5 w-3.5" />}
            ariaLabel={t('AllEnvs')}
            minMenuWidth={190}
            className="min-w-[148px]"
          />

          <SelectDropdown
            size="sm"
            searchable
            clearable
            activeHighlight
            mono
            value={filters.instance}
            options={instanceOptions}
            onChange={(v) => onChangeFilters({ ...filters, instance: v })}
            icon={<Server className="h-3.5 w-3.5" />}
            ariaLabel={t('AllInstances')}
            minMenuWidth={220}
            className="min-w-[144px]"
          />

          {/* Active Filter Pills */}
          {activeChips.map((chip) => (
            <span key={chip.label} className="rl-chip rl-chip-active h-7 py-0">
              <span className="truncate max-w-[260px]">{chip.label}</span>
              <button
                type="button"
                onClick={chip.onRemove}
                className="rounded-full p-0.5 hover:bg-brand/20"
                aria-label="Remove filter"
              >
                <X className="h-2.5 w-2.5" />
              </button>
            </span>
          ))}

          {hasFilters && (
            <button
              type="button"
              onClick={() =>
                onChangeFilters({
                  range: defaultRange,
                  from: '',
                  to: '',
                  service: '',
                  env: '',
                  instance: '',
                })
              }
              className="inline-flex h-7 items-center gap-1 rounded-md px-2 text-[11px] font-medium text-ink-muted hover:bg-surface-2 hover:text-ink-primary transition-colors whitespace-nowrap"
            >
              <RotateCcw className="h-3 w-3" />
              {t('ResetFilters')}
            </button>
          )}
        </div>

        {/* Live Mini Runtime Strip */}
        {overview?.runtime && (
          <div className="hidden xl:flex items-center gap-2 text-[11px] tabular-nums text-ink-secondary">
            <span className="inline-flex h-7 items-center gap-1.5 rounded-lg bg-surface-2 px-2.5 border border-borderc-subtle">
              <Cpu className="h-3 w-3 text-cyan-600 dark:text-cyan-400" />
              <span>CPU</span>
              <strong className="text-ink-primary">{overview.runtime.cpuUsagePercent.toFixed(1)}%</strong>
            </span>
            <span className="inline-flex h-7 items-center gap-1.5 rounded-lg bg-surface-2 px-2.5 border border-borderc-subtle">
              <span>Heap</span>
              <strong className="text-ink-primary">{formatBytes(overview.runtime.gcHeapBytes)}</strong>
            </span>
            <span className="inline-flex h-7 items-center gap-1.5 rounded-lg bg-surface-2 px-2.5 border border-borderc-subtle">
              <span>RPS</span>
              <strong className="text-emerald-600 dark:text-emerald-400">{overview.rps.toFixed(2)}</strong>
            </span>
          </div>
        )}
      </div>
    </div>
  );
};
