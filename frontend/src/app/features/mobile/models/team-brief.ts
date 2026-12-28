import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { GoalResponsible } from '../../../models/project-goals.model';
import { countText, sentenceStart } from './decide-item';

/** Why a member or the team does not work; the server names the reason as a code. */
type TeamStopReason = 'permission-ended' | 'permission-missing' | 'paused' | 'not-onboarded' | 'operator-stop' | 'no-members';

export interface TeamFacts {
  readonly state: 'working' | 'partly-working' | 'standing-still';
  readonly since?: string;
  readonly reason?: TeamStopReason;
  readonly permissionEndsAt?: string;
  /** Absent when no member needs a permission. */
  readonly permission?: 'valid' | 'ending' | 'ended';
  readonly canRenew: boolean;
  readonly members: number;
  readonly workingMembers: number;
}

export interface TeamGoal {
  readonly project: string;
  readonly projectName: string;
  readonly key: string;
  readonly title: string;
  readonly kind: 'goal' | 'limit';
  readonly state: string;
  readonly steps?: number;
  readonly stepsDone?: number;
  readonly next?: string;
  readonly waitsFor?: string;
  readonly since?: string;
  readonly check?: string;
  readonly threshold?: string;
  readonly trend?: string;
}

export interface TeamMember {
  readonly id: string;
  readonly name: string;
  readonly role: string;
  readonly department: string;
  readonly state: 'working' | TeamStopReason;
  readonly lastRun?: { readonly at: string; readonly text: string };
  readonly nextRunAt?: string;
}

export interface TeamTarget {
  readonly kind: 'card' | 'document' | 'goal';
  readonly title: string;
  readonly project: string;
  readonly key: string;
}

export interface TeamResult {
  readonly at: string;
  /** Id of the member. */
  readonly member: string;
  readonly text: string;
  readonly target?: TeamTarget;
}

/** `GET /api/workspaces/{id}/team-members/brief`. */
export interface TeamBrief {
  readonly team: TeamFacts;
  readonly goals: readonly TeamGoal[];
  readonly members: readonly TeamMember[];
  readonly activity: readonly TeamResult[];
}

export interface TeamStep {
  readonly title: string;
  readonly due: string;
  readonly state: string;
  readonly reachedAt?: string;
}

export interface TeamGoalDetail {
  readonly goal: TeamGoal;
  /** The member that answers for the goal (AGT-5559). */
  readonly responsible: GoalResponsible;
  /** Who takes the next step. */
  readonly who?: string;
  readonly steps: readonly TeamStep[];
  readonly journal: readonly { readonly at: string; readonly by: string; readonly text: string }[];
  readonly documents: readonly { readonly project: string; readonly key: string; readonly title: string }[];
}

export interface TeamMemberDetail {
  readonly member: TeamMember;
  readonly purpose: string;
  readonly results: readonly TeamResult[];
  /** Tokens of the current week. */
  readonly budget: { readonly used: number; readonly allowance: number };
  /** Absent while the member cannot answer in the chat. */
  readonly chat?: { readonly handle: string; readonly projectName: string };
}

export interface StateText {
  readonly tone: StatusTone;
  readonly label: string;
}

export interface TeamNotice {
  readonly title: string;
  readonly text: string;
  /** Renewing the permission helps and this person may do it. */
  readonly renew: boolean;
}

/** The answer of the server, or null when it is not a team. */
export function readTeamBrief(value: unknown): TeamBrief | null {
  const brief = value as Partial<TeamBrief> | null;
  return brief?.team && Array.isArray(brief.goals) && Array.isArray(brief.members) && Array.isArray(brief.activity)
    ? brief as TeamBrief : null;
}

/** "23 December", with the year when it is not this one. A calendar date without a time stays that date everywhere. */
function dateText(iso: string, now: Date): string {
  const date = new Date(/^\d{4}-\d{2}-\d{2}$/.test(iso) ? `${iso}T00:00` : iso);
  if (Number.isNaN(date.getTime())) return '';
  const year = date.getFullYear() === now.getFullYear() ? {} : { year: 'numeric' as const };
  return date.toLocaleDateString('en-GB', { day: 'numeric', month: 'long', ...year });
}

/** "today 07:00", "yesterday 18:30", "tomorrow 07:00" or "23 December". */
export function momentText(iso: string, now: Date): string {
  const at = new Date(iso);
  if (Number.isNaN(at.getTime())) return '';
  const midnight = (date: Date) => new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime();
  const days = Math.round((midnight(at) - midnight(now)) / 86_400_000);
  const day = days === 0 ? 'today' : days === -1 ? 'yesterday' : days === 1 ? 'tomorrow' : null;
  return day ? `${day} ${at.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' })}` : dateText(iso, now);
}

function sinceText(iso: string | undefined, now: Date): string {
  return iso ? ` since ${momentText(iso, now).replace(/ \d\d:\d\d$/, '')}` : '';
}

/** "8 members work on 3 goals." */
export function teamLead(brief: TeamBrief): string {
  const { team } = brief;
  if (team.members === 0) return 'No member is in the team.';
  const goals = brief.goals.filter(goal => goal.kind === 'goal').length;
  const target = goals === 0 ? '' : ` on ${countText(goals, 'goal', 'goals')}`;
  if (team.state === 'standing-still') return `None of the ${countText(team.members, 'member', 'members')} works now.`;
  if (team.state === 'partly-working') return `${team.workingMembers} of ${countText(team.members, 'member', 'members')} work${target}.`;
  return team.members === 1 ? `1 member works${target}.` : `${team.members} members work${target}.`;
}

/** What a person must know before anything else: the team stands still, or its permission ends or ended. */
export function teamNotice(team: TeamFacts, now: Date): TeamNotice | null {
  const again = team.canRenew ? 'after you renew it' : 'after the owner renews it';
  const renew = team.canRenew && (team.permission === 'ending' || team.permission === 'ended');
  if (team.state === 'standing-still') {
    const title = 'The team stands still' + sinceText(team.since, now);
    switch (team.reason) {
      // The empty member list says it.
      case 'no-members': return null;
      case 'permission-ended':
        return { title, text: `The permission of the members ended after seven days. They start again ${again}.`, renew };
      case 'paused': return { title, text: 'All members are paused. The owner starts them again on the desktop.', renew: false };
      case 'not-onboarded': return { title, text: 'The members are still being prepared. The owner starts them on the desktop.', renew: false };
      case 'operator-stop': return { title, text: 'Someone stopped all agents. The owner starts them again on the desktop.', renew: false };
      default: return { title, text: 'The members have no permission to work. The owner gives it on the desktop.', renew: false };
    }
  }
  if (team.permission === 'ended')
    return { title: 'Some members stand still' + sinceText(team.since, now), text: `Their permission ended. They start again ${again}.`, renew };
  if (team.permission === 'ending')
    return { title: `The permission ends ${momentText(team.permissionEndsAt ?? '', now)}`,
      text: `Then the team stands still. ${team.canRenew ? 'Renew it now' : 'The owner can renew it now'}, and the work goes on.`, renew };
  return null;
}

const GOAL_STATES: Readonly<Record<string, StateText>> = {
  running: { tone: 'success', label: 'On track' },
  'waiting-for-owner': { tone: 'warning', label: 'Waits for the owner' },
  'at-risk': { tone: 'warning', label: 'At risk' },
  stalled: { tone: 'warning', label: 'Stands still' },
  paused: { tone: 'neutral', label: 'Paused' },
  proposed: { tone: 'neutral', label: 'Not started' },
  achieved: { tone: 'success', label: 'Reached' },
  closed: { tone: 'neutral', label: 'Closed' },
  dropped: { tone: 'neutral', label: 'Given up' },
  healthy: { tone: 'success', label: 'Kept' },
  breached: { tone: 'danger', label: 'Not kept' },
  defined: { tone: 'neutral', label: 'Not checked yet' },
};

export function goalState(goal: TeamGoal, owner: boolean): StateText {
  if (goal.state === 'waiting-for-owner' && owner) return { tone: 'warning', label: 'Waits for you' };
  return GOAL_STATES[goal.state] ?? { tone: 'neutral', label: 'Unknown' };
}

/** "since 23 December" beside a state that a person may want to end; a running goal needs no date. */
export function goalSince(goal: TeamGoal, now: Date): string {
  return goal.state === 'running' ? '' : sinceText(goal.since, now).trim();
}

/** One entry per step, the finished ones first, for the step bar. */
export function stepBar(goal: TeamGoal): readonly { readonly index: number; readonly done: boolean }[] {
  return Array.from({ length: goal.steps ?? 0 }, (_, index) => ({ index, done: index < (goal.stepsDone ?? 0) }));
}

export function goalProgress(goal: TeamGoal): string {
  const steps = goal.steps ? `${goal.stepsDone ?? 0} of ${countText(goal.steps, 'step', 'steps')}.` : 'No steps yet.';
  const next = goal.waitsFor ?? goal.next;
  return next ? `${steps} Next: ${next}` : steps;
}

const TRENDS: Readonly<Record<string, string>> = { improving: 'getting better', steady: 'steady', worsening: 'getting worse' };

/** "Now kept, getting better. Limit: 20 minutes" */
export function limitText(goal: TeamGoal, owner: boolean): string {
  const now = [goalState(goal, owner).label.toLowerCase(), TRENDS[goal.trend ?? '']].filter(Boolean).join(', ');
  return goal.threshold ? `Now ${now}. Limit: ${goal.threshold}` : `Now ${now}. No limit is set yet`;
}

const STEP_STATES: Readonly<Record<string, StateText>> = {
  reached: { tone: 'success', label: 'Done' },
  missed: { tone: 'danger', label: 'Missed' },
  overdue: { tone: 'warning', label: 'Late' },
  moved: { tone: 'neutral', label: 'Moved' },
};

export function stepState(step: TeamStep): StateText {
  return STEP_STATES[step.state] ?? { tone: 'neutral', label: 'Open' };
}

export function stepDate(step: TeamStep, now: Date): string {
  return step.reachedAt ? `Done on ${dateText(step.reachedAt, now)}` : `Planned for ${dateText(step.due, now)}`;
}

export function memberState(member: TeamMember): StateText {
  switch (member.state) {
    case 'working': return { tone: 'success', label: 'Works' };
    case 'paused': return { tone: 'neutral', label: 'Paused' };
    case 'not-onboarded': return { tone: 'neutral', label: 'Starts soon' };
    default: return { tone: 'warning', label: 'Stopped' };
  }
}

/** "Quinn, product manager"; a member that carries its role as name shows it once. */
export function memberTitle(member: TeamMember): string {
  const role = member.role.toLowerCase();
  return member.name.toLowerCase().includes(role) ? member.name : `${member.name}, ${role}`;
}

export function initial(name: string): string {
  return (Array.from(name.trim())[0] ?? '?').toUpperCase();
}

export function lastRunText(member: TeamMember, now: Date): string {
  return member.lastRun ? `${member.lastRun.text} ${sentenceStart(momentText(member.lastRun.at, now))}` : 'No result yet';
}

export function nextRunText(member: TeamMember, now: Date): string {
  if (member.state !== 'working') return 'No run is planned while the member stands still.';
  if (!member.nextRunAt) return 'The next run starts when there is work.';
  // A planned time that has passed waits for a free place.
  return new Date(member.nextRunAt) <= now ? 'The next run starts as soon as there is a free place.'
    : `Next run: ${momentText(member.nextRunAt, now)}`;
}

/** The used share of the weekly budget, 0 to 100. */
export function budgetPercent(detail: TeamMemberDetail): number {
  const { used, allowance } = detail.budget;
  return allowance > 0 ? Math.min(100, Math.round(used / allowance * 100)) : 0;
}

/** The phone address of what a result is about; a card has no page on the phone. */
export function targetPath(target: TeamTarget): { readonly page: 'team' | 'read'; readonly subPath: readonly string[] } | null {
  if (target.kind === 'goal') return { page: 'team', subPath: ['goal', target.project, target.key] };
  return target.kind === 'document' ? { page: 'read', subPath: [target.project, target.key] } : null;
}
