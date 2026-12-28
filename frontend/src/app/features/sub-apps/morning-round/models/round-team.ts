import { goalStateLabel, isOpenGoal } from '../../../../domain/goals/goal-labels';
import type { GoalView } from '../../../../models/project-goals.model';
import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { RoundProject } from './round-project';
import type { RoundRole } from './round-role';
import { DAY_MS, counted, momentText } from './round-text';

/** The fields read from `GET /api/workspaces/{id}/team-members/instances`. */
export interface RoundInstance {
  readonly teamMemberId: string;
  readonly instanceId?: string | null;
  readonly roleId?: string | null;
  readonly name?: string | null;
  readonly displayName?: string | null;
  readonly handle?: string | null;
  readonly previousHandles?: readonly string[];
  readonly place?: { readonly kind: string; readonly id: string } | null;
  readonly state: string;
}

/** The fields read from `GET /api/workspaces/{id}/team-members/reports`. */
export interface RoundReportRecord {
  readonly id: string;
  readonly teamMemberId: string;
  readonly instanceId?: string | null;
  readonly state: string;
  readonly publishedAtUtc: string;
  readonly status?: string | null;
  readonly statusReason?: string | null;
  readonly openItems?: readonly { readonly title: string }[];
}

/** The sentence of a member's newest completed report, with its date. */
export interface RoundReport {
  readonly id: string;
  readonly sentence: string;
  readonly date: string;
  /** Set when the report is older than one day, for example "5 days old". */
  readonly age: string | null;
  readonly status: { readonly label: string; readonly tone: StatusTone } | null;
}

export interface RoundGoal {
  readonly key: string;
  readonly title: string;
  readonly state: string;
  readonly tone: StatusTone;
  /** One entry per milestone, true when it is reached. */
  readonly steps: readonly boolean[];
  readonly note: string;
}

/** A member in its first report period (`shadow`) already works and reports. */
const WORKING = new Set(['active', 'shadow']);
/** A stub stands for a session that did not run. */
const COMPLETED = new Set(['published', 'shadow']);
const REPORT_STATUS: Readonly<Record<string, { label: string; tone: StatusTone }>> = {
  good: { label: 'Good', tone: 'success' }, watch: { label: 'Watch', tone: 'warning' }, bad: { label: 'Bad', tone: 'danger' },
};
const GOAL_TONES: Readonly<Record<string, StatusTone>> = {
  healthy: 'success', 'at-risk': 'warning', breached: 'danger', running: 'running', active: 'running',
  'waiting-for-owner': 'warning', stalled: 'warning',
};

/** The working instance of a role that is placed in the project, else the one placed in the workspace. */
export function memberOf(role: RoundRole, project: RoundProject, instances: readonly RoundInstance[]): RoundInstance | null {
  const working = instances.filter(instance => (instance.roleId ?? instance.teamMemberId) === role.id && WORKING.has(instance.state));
  return working.find(instance => instance.place?.kind === 'project' && instance.place.id === project.id)
    ?? working.find(instance => !instance.place || instance.place.kind === 'workspace') ?? null;
}

/** Stable identity of a member; an older record has only its member id. */
export function idOf(instance: RoundInstance): string {
  return instance.instanceId ?? instance.teamMemberId;
}

/** The name Studio has for a member. */
export function nameOf(instance: RoundInstance, role: RoundRole): string {
  return instance.name?.trim() || instance.displayName?.trim() || role.title;
}

/** The newest completed report of a member, or null without one. */
export function latestReport(instance: RoundInstance, reports: readonly RoundReportRecord[], nowMs: number): RoundReport | null {
  const [report] = reports
    .filter(row => COMPLETED.has(row.state) && Number.isFinite(Date.parse(row.publishedAtUtc))
      && (row.instanceId && instance.instanceId ? row.instanceId === instance.instanceId : row.teamMemberId === instance.teamMemberId))
    .sort((a, b) => Date.parse(b.publishedAtUtc) - Date.parse(a.publishedAtUtc));
  if (!report) return null;
  const at = Date.parse(report.publishedAtUtc);
  return {
    id: report.id,
    sentence: report.statusReason?.trim() || report.openItems?.[0]?.title?.trim() || 'The report has no open item.',
    date: momentText(new Date(at), new Date(nowMs)),
    age: nowMs - at > DAY_MS ? `${counted(Math.floor((nowMs - at) / DAY_MS), 'day', 'days')} old` : null,
    status: REPORT_STATUS[report.status ?? ''] ?? null,
  };
}

/** The goals of the project that this member leads; a goal without a team lead belongs to its answering member. */
export function goalsOf(instance: RoundInstance, goals: readonly GoalView[]): RoundGoal[] {
  const handles = new Set([instance.handle, ...(instance.previousHandles ?? [])].filter(handle => !!handle));
  return goals
    .filter(goal => isOpenGoal(goal) && handles.has(goal.teamLeadInstance ?? (goal.teamLeadRole ? null : goal.owner)))
    .map(goal => {
      const state = goal.computedState ?? goal.state;
      const steps = (goal.milestones ?? []).map(milestone => milestone.state === 'reached');
      return {
        key: goal.key, title: goal.title, state: goalStateLabel(state), tone: GOAL_TONES[state] ?? 'neutral', steps,
        note: steps.length ? `${steps.filter(Boolean).length} of ${counted(steps.length, 'step', 'steps')}` : '',
      };
    });
}
