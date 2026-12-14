/**
 * The part of a department overview row (`GET /api/workspaces/{id}/team-members/departments`)
 * the Overview tile reads: the status of the latest completed department report.
 */
export interface DepartmentStatusRow {
  readonly instanceId: string;
  readonly name: string;
  readonly report: { readonly status?: string | null } | null;
}

export interface DepartmentTally {
  readonly good: number;
  readonly watch: number;
  readonly bad: number;
  /** Departments without a completed report yet. */
  readonly pending: number;
  /** good + watch + bad + pending (R3). */
  readonly total: number;
  readonly worst: 'good' | 'watch' | 'bad' | null;
}

/** Counts departments by report status; null while no workspace answered. */
export function departmentTally(rows: readonly DepartmentStatusRow[] | null): DepartmentTally | null {
  if (!rows || rows.length === 0) return null;
  const count = (status: string) => rows.filter(row => row.report?.status === status).length;
  const good = count('good');
  const watch = count('watch');
  const bad = count('bad');
  const pending = rows.length - good - watch - bad;
  const worst = bad > 0 ? 'bad' : watch > 0 ? 'watch' : good > 0 ? 'good' : null;
  return { good, watch, bad, pending, total: rows.length, worst };
}
