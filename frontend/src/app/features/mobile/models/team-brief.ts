import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { dateText, momentText, type TeamBrief, type TeamFacts, type TeamGoal, type TeamMember, type TeamPermissionDuration, type TeamResult, type TeamTarget } from '../../../domain/team/team-brief';
import type { GoalResponsible } from '../../../models/project-goals.model';
import { countText, sentenceStart } from '../../decide';
import type { MobileRoute } from './mobile-route';
import { numberWord } from './words';
export { initial, momentText, readTeamBrief } from '../../../domain/team/team-brief';
export type { TeamBrief, TeamFacts, TeamGoal, TeamMember, TeamResult, TeamTarget } from '../../../domain/team/team-brief';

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
  /** The goal's own document (AGT-5554); absent without one. */
  readonly page?: { readonly project: string; readonly key: string; readonly title: string };
}

/** One achieved, closed or dropped goal (AGT-5558). */
export interface TeamArchivedGoal {
  readonly project: string;
  readonly key: string;
  readonly title: string;
  readonly state: string;
  /** Who answers for the goal; absent when nobody is known. */
  readonly by?: string;
  readonly at?: string;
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

/** "tomorrow, 09:00" */
export function momentLine(iso: string, now: Date): string {
  return momentText(iso, now).replace(/ (\d\d:\d\d)$/, ', $1');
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

interface RenewalTexts {
  readonly button: string;
  readonly renewed: string;
  readonly sheet: string;
}

const datedRenewal = (days: number): RenewalTexts => ({
  button: `Renew for ${days} days`,
  renewed: `The permission is renewed for ${days} days.`,
  sheet: `The members get their permission for ${days} more days. This needs your second factor.`,
});

const RENEWALS: Readonly<Record<TeamPermissionDuration, RenewalTexts>> = {
  '7-days': datedRenewal(7),
  '30-days': datedRenewal(30),
  '90-days': datedRenewal(90),
  'until-ended': {
    button: 'Continue the team',
    renewed: 'The team works until you end it.',
    sheet: 'The members may work until you end it. This needs your second factor.',
  },
};

/** The words around a renewal, by the duration the Owner chose; without a known one they name no number. */
export function renewalTexts(duration: TeamPermissionDuration | undefined): RenewalTexts {
  return (duration && RENEWALS[duration]) ?? {
    button: 'Renew the permission',
    renewed: 'The permission is renewed.',
    sheet: 'The members get their permission again. This needs your second factor.',
  };
}

function sinceText(iso: string | undefined, now: Date): string {
  return iso ? ` since ${momentText(iso, now).replace(/ \d\d:\d\d$/, '')}` : '';
}

/** "Six members work for you." */
export function teamLead({ team }: TeamBrief): string {
  if (team.members === 0) return 'No member is in the team.';
  if (team.state === 'standing-still') return `None of the ${countText(team.members, 'member', 'members')} works now.`;
  if (team.state === 'partly-working') return `${team.workingMembers} of ${countText(team.members, 'member', 'members')} work.`;
  return `${numberWord(team.members)} ${team.members === 1 ? 'member works' : 'members work'}${team.canRenew ? ' for you' : ''}.`;
}

/** The permission of the members in a few words, for the row below them; null without a member. */
export function permissionState(team: TeamFacts, now: Date): StateText | null {
  if (team.members === 0) return null;
  const at = team.permissionEndsAt;
  if (team.permission === 'ended' && team.state === 'partly-working') return { tone: 'warning', label: 'Ended for some members' };
  // A copy on this device can be older than the end.
  if (team.permission === 'ended' || at && new Date(at) <= now)
    return { tone: 'warning', label: at ? `Ended ${momentLine(at, now)}` : 'Ended' };
  if (team.permission && at) return { tone: team.permission === 'ending' ? 'warning' : 'success', label: `Ends ${momentLine(at, now)}` };
  if (team.permission) return { tone: 'success', label: `Holds until ${team.canRenew ? 'you end' : 'the owner ends'} it` };
  if (team.reason === 'permission-paused') return { tone: 'warning', label: 'Paused' };
  if (team.reason === 'permission-missing') return { tone: 'warning', label: 'Missing' };
  return { tone: 'neutral', label: 'Not in use now' };
}

/** What a person must know before anything else: the team stands still, members paused, or the permission ends or ended. */
export function teamNotice(team: TeamFacts, now: Date): TeamNotice | null {
  const again = team.canRenew ? 'after you renew it' : 'after the owner renews it';
  const renew = team.canRenew && (team.permission === 'ending' || team.permission === 'ended');
  const paused = 'The members completed no run for 30 days, so they paused. '
    + `They start again ${team.canRenew ? 'after you continue them' : 'after the owner continues them'}.`;
  if (team.state === 'standing-still') {
    const title = 'The team stands still' + sinceText(team.since, now);
    switch (team.reason) {
      // The empty member list says it.
      case 'no-members': return null;
      case 'permission-ended':
        return { title, text: `The permission of the members ended. They start again ${again}.`, renew };
      case 'permission-paused': return { title, text: paused, renew: team.canRenew };
      case 'paused': return { title, text: 'All members are paused. The owner starts them again on the desktop.', renew: false };
      case 'not-onboarded': return { title, text: 'The members are still being prepared. The owner starts them on the desktop.', renew: false };
      case 'operator-stop': return { title, text: 'Someone stopped all agents. The owner starts them again on the desktop.', renew: false };
      default: return { title, text: 'The members have no permission to work. The owner gives it on the desktop.', renew: false };
    }
  }
  if (team.permission === 'ended')
    return { title: 'Some members stand still' + sinceText(team.since, now), text: `Their permission ended. They start again ${again}.`, renew };
  if (team.reason === 'permission-paused') return { title: 'Some members paused', text: paused, renew: team.canRenew };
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

/** The ended goals; the archive holds them. */
export function isEnded(goal: Pick<TeamGoal, 'state'>): boolean {
  return ['achieved', 'closed', 'dropped'].includes(goal.state);
}

/** "Quinn · 23 December" */
export function archivedText(goal: TeamArchivedGoal, now: Date): string {
  return [goal.by, goal.at ? dateText(goal.at, now) : null].filter(Boolean).join(' · ');
}

export function goalState(goal: Pick<TeamGoal, 'state'>, owner: boolean): StateText {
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

/** "3 of 5 steps" */
export function stepsText(goal: TeamGoal): string {
  return goal.steps ? `${goal.stepsDone ?? 0} of ${countText(goal.steps, 'step', 'steps')}` : 'No steps yet';
}

/** Name and role of the member that answers for a goal; without one the name is null, and a goal held by the Owner has no role. */
export function responsibleOf({ filled, name, handle, role }: GoalResponsible): { readonly name: string | null; readonly role: string } {
  return { name: filled ? name || handle || 'A member' : null, role: role ?? '' };
}

export function goalProgress(goal: TeamGoal): string {
  const steps = `${stepsText(goal)}.`;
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
    case 'permission-paused': return { tone: 'warning', label: 'Paused' };
    case 'not-onboarded': return { tone: 'neutral', label: 'Starts soon' };
    default: return { tone: 'warning', label: 'Stopped' };
  }
}

/** The role beside the name; null for a member that carries its role as name. */
export function memberRole(member: TeamMember): string | null {
  const role = member.role.toLowerCase();
  return member.name.toLowerCase().includes(role) ? null : role;
}

/** "Checks the goal “A new version every day” now"; null while no session runs. */
export function sessionText({ session }: TeamMember): string | null {
  if (!session) return null;
  const { kind, target } = session;
  const at = target ? ` at ${target}` : '';
  switch (kind) {
    case 'goal-check': return target ? `Checks the goal “${target}” now` : 'Checks a goal now';
    case 'weekly-look': return `Takes the weekly look${at} now`;
    case 'regular-look': return `Takes a regular look${at} now`;
    case 'second-try': return 'Tries the last work again now';
    case 'asked': return 'Works on a request of a person now';
    default: return 'Works now';
  }
}

/** Roles whose id is not their title in lower case. */
const ROLE_IDS: Readonly<Record<string, string>> = { 'deployment-and-hosting': 'deployment-hosting', review: 'review-lead' };

/** The id of an agent role from its title, for the portrait: "Chief of staff" is `chief-of-staff`. */
export function roleId(title: string): string {
  const id = title.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
  return ROLE_IDS[id] ?? id;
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

/** The used share of the weekly budget in percent, also above 100; null without a budget to measure it by. */
export function budgetPercent(detail: TeamMemberDetail): number | null {
  const { used, allowance } = detail.budget;
  return allowance > 0 ? Math.round(used / allowance * 100) : null;
}

/** The phone address of what a result is about. */
export function targetPath(target: TeamTarget): MobileRoute {
  switch (target.kind) {
    case 'goal': return { page: 'team', subPath: ['goal', target.project, target.key] };
    case 'document': return { page: 'read', subPath: [target.project, target.key] };
    case 'card': return { page: 'card', subPath: [target.key] };
  }
}
