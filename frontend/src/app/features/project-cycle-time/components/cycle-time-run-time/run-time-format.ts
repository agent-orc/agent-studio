import {
  RUN_TIME_CATEGORIES,
  RUN_TIME_CATEGORY_LABELS,
  type RunTimeCategory,
  type RunTimeCategoryShare,
  type RunTimeDay,
} from '../../models/project-run-time.model';

export function peakMemory(bytes: number | null): string {
  if (bytes === null || !Number.isFinite(bytes)) return '–';
  if (bytes > 0 && bytes < 1024 ** 2) return '<1 MiB';
  return bytes >= 1024 ** 3 ? `${(bytes / 1024 ** 3).toFixed(1)} GiB` : `${Math.round(bytes / 1024 ** 2)} MiB`;
}

/** `36.5 %`; null and non-finite values render as an en dash. */
export function formatShare(share: number | null | undefined): string {
  if (share === null || share === undefined || !Number.isFinite(share)) return '–';
  return `${(share * 100).toFixed(1)} %`;
}

const seconds = new Intl.NumberFormat('en-US', { maximumFractionDigits: 2 });

export function formatCpuTime(value: number | null): string {
  if (value === null || !Number.isFinite(value)) return '–';
  return value > 0 && value < 0.01 ? '<0.01 s' : `${seconds.format(value)} s`;
}

/** Hours with one decimal (`954.2 h`), or minutes below one hour (`42 min`). */
export function formatHours(seconds: number | null | undefined): string {
  if (seconds === null || seconds === undefined || !Number.isFinite(seconds)) return '–';
  if (seconds < 3600) return `${Math.round(seconds / 60)} min`;
  return `${(seconds / 3600).toFixed(1)} h`;
}

/** Minutes with one decimal (`13.3 min`) for medians of checks and reviews. */
export function formatMinutes(seconds: number | null | undefined): string {
  if (seconds === null || seconds === undefined || !Number.isFinite(seconds)) return '–';
  return `${(seconds / 60).toFixed(1)} min`;
}

export function categoryLabel(category: string): string {
  return RUN_TIME_CATEGORY_LABELS[category as RunTimeCategory] ?? category;
}

/** One stacked-bar segment; `percent` is the flex basis. */
export interface ShareSegment {
  category: string;
  label: string;
  seconds: number;
  share: number;
  percent: number;
}

/** Shares in category order, without empty categories. */
export function shareSegments(categories: readonly RunTimeCategoryShare[]): ShareSegment[] {
  return [...categories]
    .filter(c => c.seconds > 0)
    .sort((a, b) => order(a.category) - order(b.category))
    .map(c => ({ category: c.category, label: c.label, seconds: c.seconds, share: c.share, percent: c.share * 100 }));
}

/** One day column of the hours-per-day chart: segments in category order, height relative to the busiest day. */
export interface DayColumn {
  day: string;
  label: string;
  /** Day of the month for the narrow chart axis; the tooltip and table carry the full label. */
  short: string;
  totalSeconds: number;
  heightPercent: number;
  segments: { category: string; label: string; seconds: number; percent: number }[];
}

export function dayColumns(days: readonly RunTimeDay[], kind: RunTimeDay['kind']): DayColumn[] {
  const rows = days.filter(d => d.kind === kind);
  const totals = rows.map(d => Object.values(d.seconds).reduce((sum: number, s) => sum + (s ?? 0), 0));
  const max = Math.max(0, ...totals);
  return rows.map((d, index) => {
    const total = totals[index];
    return {
      day: d.day,
      label: dayLabel(d.day),
      short: Number.isNaN(new Date(d.day).getTime()) ? d.day : String(new Date(d.day).getUTCDate()),
      totalSeconds: total,
      heightPercent: max > 0 ? (total / max) * 100 : 0,
      segments: RUN_TIME_CATEGORIES
        .filter(c => (d.seconds[c] ?? 0) > 0)
        .map(c => ({
          category: c,
          label: RUN_TIME_CATEGORY_LABELS[c],
          seconds: d.seconds[c] ?? 0,
          percent: total > 0 ? ((d.seconds[c] ?? 0) / total) * 100 : 0,
        })),
    };
  });
}

/** Categories present on any day of the kind, in category order: the columns of the table view. */
export function dayCategories(days: readonly RunTimeDay[], kind: RunTimeDay['kind']): RunTimeCategory[] {
  return RUN_TIME_CATEGORIES.filter(c => days.some(d => d.kind === kind && (d.seconds[c] ?? 0) > 0));
}

/** `Mon 1 Dec` in UTC: the backend buckets days in UTC. */
export function dayLabel(iso: string): string {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return iso;
  return date.toLocaleDateString('en-GB', { weekday: 'short', day: 'numeric', month: 'short', timeZone: 'UTC' });
}

function order(category: string): number {
  const index = RUN_TIME_CATEGORIES.indexOf(category as RunTimeCategory);
  return index < 0 ? RUN_TIME_CATEGORIES.length : index;
}
