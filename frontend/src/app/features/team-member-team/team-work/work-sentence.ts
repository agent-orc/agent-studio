import type { TeamFacts } from '../../../domain/team/team-brief';
import { clockText, nameList, type TeamWork } from './team-work.model';

export interface WorkFacts {
  readonly members: number;
  /** How many of the members can work now. */
  readonly working: number;
  readonly goals: number;
  /** Names of the members whose session runs. */
  readonly running: readonly string[];
  /** The first planned session. */
  readonly next?: { readonly name: string; readonly at: string };
}

/** What the state sentence reads from the answer. */
export function workFacts(work: TeamWork): WorkFacts {
  const name = (id: string) => work.members.find(member => member.id === id)?.name ?? 'A member';
  const next = work.next.find(session => !session.running);
  return {
    members: work.team.members, working: work.team.workingMembers,
    goals: work.goals.filter(goal => goal.kind === 'goal').length,
    running: [...new Set(work.next.filter(session => session.running).map(session => name(session.member)))],
    ...(next ? { next: { name: name(next.member), at: next.at } } : {}),
  };
}

/** "8 members work on 3 goals. Riley is working now, Jordan starts at 08:00." */
export function workSentence(facts: WorkFacts, now: Date): string {
  const { running, next } = facts;
  const starts = next ? `${next.name} starts ${startText(new Date(next.at), now)}` : '';
  const works = running.length ? `${nameList(running)} ${running.length === 1 ? 'is' : 'are'} working now` : '';
  return `${team(facts)}. ${[works, starts].filter(Boolean).join(', ') || 'No run is planned'}.`;
}

function team({ members, working, goals }: WorkFacts): string {
  const count = `${members} ${members === 1 ? 'member' : 'members'}`;
  if (goals === 0) return `${count} ${members === 1 ? 'has' : 'have'} no goal yet`;
  const target = `on ${goals} ${goals === 1 ? 'goal' : 'goals'}`;
  return working < members ? `${working} of ${count} ${working === 1 ? 'works' : 'work'} ${target}`
    : `${count} ${members === 1 ? 'works' : 'work'} ${target}`;
}

function startText(at: Date, now: Date): string {
  if (at <= now) return 'as soon as there is a free place';
  return at.toDateString() === now.toDateString() ? `at ${clockText(at)}`
    : `on ${at.toLocaleDateString('en-GB', { weekday: 'long' })} at ${clockText(at)}`;
}

export interface WorkNotice {
  readonly label: string;
  readonly text: string;
  /** The one action that helps: renew the permission, or go to the members. */
  readonly action: 'renew' | 'people' | null;
}

/** What replaces the facts while the team stands still or is about to; null while it works. */
export function workNotice(team: TeamFacts, now: Date): WorkNotice | null {
  const who = team.canRenew ? 'you renew' : 'the owner renews';
  if (team.state === 'standing-still') {
    const since = team.since ? ` since ${new Date(team.since).toLocaleDateString('en-GB', { day: 'numeric', month: 'long' })}` : '';
    const label = `Standing still${since}`;
    const people = team.canRenew ? 'people' as const : null;
    switch (team.reason) {
      case 'permission-ended':
        return { label, text: `The team's permission has ended. No member starts until ${who} it.`, action: team.canRenew ? 'renew' : null };
      case 'permission-paused':
        return { label, text: `The members completed no run for 30 days, so they paused. No member starts until ${who} the permission.`,
          action: team.canRenew ? 'renew' : null };
      case 'no-members': return { label, text: 'No member is active in this team.', action: people };
      case 'not-onboarded': return { label, text: 'The members are still being hired. They start when their trial has ended.', action: people };
      case 'paused': return { label, text: 'All members are paused. A member starts again when the owner resumes it.', action: people };
      case 'operator-stop': return { label, text: 'Someone stopped all agents of this Studio. No member starts until the owner lifts the stop.', action: null };
      default: return { label, text: 'The members have no permission to work. A member gets a new one when the owner activates it again.', action: people };
    }
  }
  if (team.permission !== 'ending' || !team.permissionEndsAt) return null;
  return { label: 'Permission ends soon', action: team.canRenew ? 'renew' : null,
    text: `The team's permission ends ${remaining(new Date(team.permissionEndsAt), now)}. After that no member starts until ${who} it.` };
}

function remaining(end: Date, now: Date): string {
  const hours = Math.floor((end.getTime() - now.getTime()) / 3_600_000);
  return hours < 1 ? 'in less than an hour' : `in ${hours} ${hours === 1 ? 'hour' : 'hours'}`;
}
