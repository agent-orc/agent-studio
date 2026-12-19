import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

type ReportStatus = 'good' | 'watch' | 'bad';

/** Fields read from `GET /api/workspaces/{id}/team-members/departments`. */
export interface DepartmentStatusRow {
  readonly projectId: string;
  readonly instanceId: string;
  readonly name: string;
  readonly report: {
    readonly status: ReportStatus;
    readonly figures: readonly { readonly name: string; readonly value: number; readonly unit: string }[];
  } | null;
  readonly nextWake: { readonly atUtc: string } | null;
}

export interface OverviewDepartment extends DepartmentStatusRow {
  readonly key: string;
  readonly projectName: string;
}

export const DEPARTMENT_STATUS: Record<ReportStatus | 'pending', { label: string; tone: StatusTone }> = {
  good: { label: 'Good', tone: 'success' },
  watch: { label: 'Watch', tone: 'warning' },
  bad: { label: 'Bad', tone: 'danger' },
  pending: { label: 'No report yet', tone: 'neutral' },
};

export interface DepartmentTally {
  readonly good: number;
  readonly watch: number;
  readonly bad: number;
  /** Departments without a completed report yet. */
  readonly pending: number;
  /** good + watch + bad + pending (R3). */
  readonly total: number;
  readonly worst: ReportStatus | 'pending';
}

/** Counts departments by report status; null while no workspace answered. */
export function departmentTally(rows: readonly DepartmentStatusRow[] | null): DepartmentTally | null {
  if (!rows) return null;
  const count = (status: string) => rows.filter(row => row.report?.status === status).length;
  const good = count('good');
  const watch = count('watch');
  const bad = count('bad');
  const pending = rows.length - good - watch - bad;
  const worst = bad > 0 ? 'bad' : watch > 0 ? 'watch' : good > 0 ? 'good' : 'pending';
  return { good, watch, bad, pending, total: rows.length, worst };
}
