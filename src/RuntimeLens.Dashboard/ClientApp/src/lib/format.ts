import { getBootConfig } from './config';

const LOCALES: Record<string, string> = { en: 'en-US', tr: 'tr-TR', de: 'de-DE', fr: 'fr-FR', ar: 'ar-u-nu-latn' };

let locale = LOCALES.en;
const numberFormats = new Map<string, Intl.NumberFormat>();

/** Numbers, percentages, and relative times follow the language of the user interface. */
export function setFormatLanguage(language: string): void {
  locale = LOCALES[language] ?? language;
  numberFormats.clear();
}

export const getLocale = (): string => locale;

/** Keeps a number and its unit together and in order inside right-to-left text. */
const isolate = (value: string): string => (locale.startsWith('ar') ? `\u2066${value}\u2069` : value);

function toNumber(value: unknown): number {
  const number = Number(value ?? 0);
  return Number.isFinite(number) ? number : 0;
}

/** Text helper for values that come from telemetry and may have any type. */
export const text = (value: unknown): string => (value == null ? '' : String(value));

export const includesText = (value: unknown, search: string): boolean => text(value).toLowerCase().includes(search.trim().toLowerCase());

export function formatNumber(value: unknown, maximumFractionDigits = 0): string {
  const key = String(maximumFractionDigits);
  let format = numberFormats.get(key);
  if (!format) numberFormats.set(key, (format = new Intl.NumberFormat(locale, { maximumFractionDigits })));
  return format.format(toNumber(value));
}

export function formatPercent(value: unknown, maximumFractionDigits = 1): string {
  const key = `p${maximumFractionDigits}`;
  let format = numberFormats.get(key);
  if (!format) numberFormats.set(key, (format = new Intl.NumberFormat(locale, { style: 'percent', maximumFractionDigits })));
  const number = toNumber(value);
  const smallest = 10 ** -maximumFractionDigits;
  // "0 %" would hide that something happened.
  return number > 0 && number < smallest ? `<${format.format(smallest / 100)}` : format.format(number / 100);
}

export function formatCompact(value: unknown): string {
  const number = toNumber(value);
  const magnitude = Math.abs(number);
  if (magnitude >= 999_950_000) return `${formatNumber(number / 1e9, 1)}B`;
  if (magnitude >= 999_950) return `${formatNumber(number / 1e6, 1)}M`;
  if (magnitude >= 10_000) return `${formatNumber(number / 1e3, 1)}K`;
  return formatNumber(number, Number.isInteger(number) ? 0 : 1);
}

export const formatDuration = (milliseconds: unknown): string => isolate(describeDuration(toNumber(milliseconds)));

function describeDuration(value: number): string {
  const magnitude = Math.abs(value);
  if (magnitude === 0) return '0 ms';
  if (magnitude < 1) return `${formatNumber(value, 2)} ms`;
  if (magnitude < 100) return `${formatNumber(value, 1)} ms`;
  if (magnitude < 1000) return `${formatNumber(value)} ms`;
  if (magnitude < 60_000) return `${formatNumber(value / 1000, 2)} s`;
  const seconds = Math.round(magnitude / 1000);
  return `${value < 0 ? '-' : ''}${Math.floor(seconds / 60)} min ${seconds % 60} s`;
}

export function formatBytes(bytes: unknown): string {
  const value = toNumber(bytes);
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let scaled = Math.abs(value);
  let unit = 0;
  while (scaled >= 1024 && unit < units.length - 1) {
    scaled /= 1024;
    unit += 1;
  }
  const digits = unit === 0 || scaled >= 100 ? 0 : 1;
  return isolate(`${value < 0 ? '-' : ''}${formatNumber(scaled, digits)} ${units[unit]}`);
}

/** Calls per second, or per minute when there is less than one per second. */
export const formatRate = (perSecond: unknown): string => isolate(describeRate(toNumber(perSecond)));

function describeRate(value: number): string {
  if (value === 0) return '0/s';
  if (value >= 1) return `${formatCompact(value >= 100 ? Math.round(value) : Math.round(value * 10) / 10)}/s`;
  const perMinute = value * 60;
  if (perMinute >= 1) return `${formatNumber(perMinute, perMinute < 10 ? 1 : 0)}/min`;
  return `${formatNumber(Math.max(0.1, perMinute * 60), 1)}/h`;
}

/** A value with the unit it was recorded in. */
export function formatValue(value: number, unit: string | null | undefined): string {
  const name = text(unit);
  switch (name.toLowerCase()) {
    case 'ms':
    case 'milliseconds':
      return formatDuration(value);
    case 's':
    case 'seconds':
      return formatDuration(value * 1000);
    case 'by':
    case 'b':
    case 'bytes':
      return formatBytes(value);
    case 'mb':
      return formatBytes(value * 1_048_576);
    case '%':
    case 'percent':
      return formatPercent(value);
    case 'req/s':
      return formatRate(value);
    case 'count':
    case 'req':
    case 'calls':
    case 'traces':
    case 'exceptions':
    case 'threads':
      return formatCompact(value);
    default:
      // "{request}" and "1" are notations for plain numbers.
      return isolate(`${formatNumber(value, Math.abs(value) >= 100 ? 0 : 2)}${name && !name.startsWith('{') && name !== '1' ? ` ${name}` : ''}`);
  }
}

interface DateParts {
  year: number;
  month: number;
  day: number;
  hour: number;
  minute: number;
  second: number;
  millisecond: number;
}

const usesUtc = (): boolean => getBootConfig().useUtcTimestamp;

function getParts(date: Date): DateParts {
  return usesUtc()
    ? {
        year: date.getUTCFullYear(), month: date.getUTCMonth() + 1, day: date.getUTCDate(),
        hour: date.getUTCHours(), minute: date.getUTCMinutes(), second: date.getUTCSeconds(), millisecond: date.getUTCMilliseconds(),
      }
    : {
        year: date.getFullYear(), month: date.getMonth() + 1, day: date.getDate(),
        hour: date.getHours(), minute: date.getMinutes(), second: date.getSeconds(), millisecond: date.getMilliseconds(),
      };
}

const pad = (value: number, length = 2): string => String(value).padStart(length, '0');

function parse(value: string | number | Date | null | undefined): Date | null {
  if (value == null || value === '') return null;
  const date = value instanceof Date ? value : new Date(value);
  return Number.isNaN(date.getTime()) ? null : date;
}

/** All views show times in the configured zone and in the same sortable notation. */
export function formatTimestamp(value: string | number | Date | null | undefined, withMilliseconds = true): string {
  const date = parse(value);
  if (!date) return '—';
  const p = getParts(date);
  return `${p.year}-${pad(p.month)}-${pad(p.day)} ${pad(p.hour)}:${pad(p.minute)}:${pad(p.second)}${withMilliseconds ? `.${pad(p.millisecond, 3)}` : ''}`;
}

/** Date and time where there is room, only the time on small screens. */
export const splitTimestamp = (value: string | number | Date | null | undefined): [string, string] => {
  const full = formatTimestamp(value);
  const space = full.indexOf(' ');
  return space < 0 ? ['', full] : [full.slice(0, space), full.slice(space + 1)];
};

export function formatShortTime(value: string | number | Date | null | undefined): string {
  const date = parse(value);
  if (!date) return '';
  const p = getParts(date);
  return `${pad(p.hour)}:${pad(p.minute)}:${pad(p.second)}`;
}

/** Axis labels only carry the parts that differ between neighbors. */
export function formatAxisTime(value: number, stepSeconds: number, spanMs: number): string {
  const p = getParts(new Date(value));
  const time = `${pad(p.hour)}:${pad(p.minute)}${stepSeconds < 60 && p.second !== 0 ? `:${pad(p.second)}` : ''}`;
  if (stepSeconds >= 86_400) return `${pad(p.month)}-${pad(p.day)}`;
  return spanMs > 86_400_000 ? `${pad(p.month)}-${pad(p.day)} ${time}` : time;
}

/** Start and end of an interval; the end only repeats what is different. */
export function formatInterval(start: number, stepSeconds: number): string {
  const precision = stepSeconds % 60 === 0 ? 16 : 19;
  const from = formatTimestamp(start, false).slice(0, precision);
  const to = formatTimestamp(start + stepSeconds * 1000, false).slice(0, precision);
  return `${from} – ${from.slice(0, 10) === to.slice(0, 10) ? to.slice(11) : to}`;
}

export function formatRelativeTime(value: string | null | undefined): string {
  const date = parse(value);
  if (!date) return '—';
  const seconds = Math.round((date.getTime() - Date.now()) / 1000);
  const format = new Intl.RelativeTimeFormat(locale, { numeric: 'auto', style: 'short' });
  const magnitude = Math.abs(seconds);
  if (magnitude < 60) return format.format(Math.min(0, seconds), 'second');
  if (magnitude < 3600) return format.format(Math.round(seconds / 60), 'minute');
  if (magnitude < 86_400) return format.format(Math.round(seconds / 3600), 'hour');
  return format.format(Math.round(seconds / 86_400), 'day');
}

const formatUnit = (value: number, unit: string): string => new Intl.NumberFormat(locale, { style: 'unit', unit, unitDisplay: 'short' }).format(value);

export function formatUptime(seconds: unknown): string {
  const total = Math.max(0, Math.floor(toNumber(seconds)));
  const parts: Array<[number, string]> = [
    [Math.floor(total / 86_400), 'day'],
    [Math.floor((total % 86_400) / 3600), 'hour'],
    [Math.floor((total % 3600) / 60), 'minute'],
    [total % 60, 'second'],
  ];
  const first = parts.findIndex(([value]) => value > 0);
  return (first < 0 ? parts.slice(3) : parts.slice(first, first + 2).filter(([value]) => value > 0)).map(([value, unit]) => formatUnit(value, unit)).join(' ');
}

/** Input fields hold a wall clock time without a zone; it means the zone all other times are shown in. */
export function parseInputTime(value: string): Date | null {
  if (!value) return null;
  const hasZone = /(?:Z|[+-]\d{2}:?\d{2})$/i.test(value);
  return parse(hasZone || !usesUtc() ? value : `${value}Z`);
}

export function toInputTime(date: Date): string {
  const p = getParts(date);
  return `${p.year}-${pad(p.month)}-${pad(p.day)}T${pad(p.hour)}:${pad(p.minute)}:${pad(p.second)}`;
}

export function getTimeZoneLabel(): string {
  if (usesUtc()) return 'UTC';
  const offset = -new Date().getTimezoneOffset();
  return `UTC${offset < 0 ? '-' : '+'}${pad(Math.floor(Math.abs(offset) / 60))}:${pad(Math.abs(offset) % 60)}`;
}
