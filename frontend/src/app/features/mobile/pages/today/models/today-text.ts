import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { DecideItem } from '../../../../decide';
import type { MobilePageId } from '../../../models/mobile-route';
import { duration } from '../../../models/moment';
import type { MobilePageState } from '../../../models/state-line';
import { goalProgress, goalState, momentText, roleId, targetPath, type TeamBrief, type TeamFacts, type TeamGoal } from '../../../models/team-brief';
import type { NowDay, NowResponse } from '../../now/models/now.model';
import { versionName } from '../../now/models/now-text';
import type { ReadingItem } from '../../read/models/reading-item';

const DAY_MS = 86_400_000;
const MAX_NEEDS = 2;
const MAX_CHANGES = 3;
const NUMBERS = ['No', 'One', 'Two', 'Three', 'Four', 'Five', 'Six', 'Seven', 'Eight', 'Nine', 'Ten'];

interface PhoneLink {
  readonly page: MobilePageId;
  readonly subPath: readonly string[];
}

/** The sources of "What has changed". */
export type TodaySource = 'now' | 'team' | 'documents';

/** What a visit saw, to compare the next one with. */
export interface TodaySeen {
  readonly at: number;
  /** When each source answered last. One that failed keeps its earlier time, so its news shows at the next visit. */
  readonly read: Readonly<Partial<Record<TodaySource, number>>>;
  /** The finished cards of the last day the server named, and when it named them. */
  readonly day: { readonly at: number; readonly date: string; readonly finished: number } | null;
  /** Finished steps per goal, by {@link goalId}. */
  readonly steps: Readonly<Record<string, number>> | null;
}

export interface TodayNeed {
  readonly id: string;
  readonly title: string;
  readonly why: string;
  readonly link: PhoneLink;
  /** The waiting item; null for the permission of the team. */
  readonly occurrenceId: string | null;
}

export function goalId(goal: Pick<TeamGoal, 'project' | 'key'>): string {
  return `${goal.project}/${goal.key}`;
}

/** "Two", and digits above ten. */
function numberWord(value: number): string {
  return NUMBERS[value] ?? String(value);
}

function cards(value: number): string {
  return `${value} ${value === 1 ? 'card' : 'cards'}`;
}

/** "yesterday, 18:40" */
function since(at: number, now: Date): string {
  return momentText(new Date(at).toISOString(), now).replace(/ (\d\d:\d\d)$/, ', $1');
}

export function greeting(now: Date, name: string | null): string {
  const hour = now.getHours();
  const part = hour >= 5 && hour < 12 ? 'morning' : hour >= 12 && hour < 18 ? 'afternoon' : 'evening';
  const first = name?.trim().split(/\s+/)[0];
  return `Good ${part}${first ? `, ${first}` : ''}`;
}

/** The permission of the team when this person has to act: it ends within 24 hours, or its end stopped members. */
function permissionNeed(team: TeamFacts, now: Date): TodayNeed | null {
  if (!team.canRenew) return null;
  const need = (title: string, why: string): TodayNeed =>
    ({ id: 'permission', title, why, link: { page: 'team', subPath: [] }, occurrenceId: null });
  const left = team.permissionEndsAt ? Date.parse(team.permissionEndsAt) - now.getTime() : NaN;
  const all = team.state === 'standing-still' ? 'The team stands still.' : 'Some members stand still.';
  if (team.reason === 'permission-paused') return need('May the team work again?', `${all} Their permission paused.`);
  // An answer that is kept on this device can be older than the end.
  if (team.permission === 'ended' || left <= 0)
    return need('May the team work again?', team.permission === 'ended' ? `${all} Their permission ended.` : 'The permission ended.');
  return left <= DAY_MS
    ? need('May the team keep working?', `The permission ends ${since(now.getTime() + left, now)}. Then the team stops.`) : null;
}

/** Everything that needs the person today, the most held cards first. */
export function todayNeeds(items: readonly DecideItem[], team: TeamFacts | null, now: Date): readonly TodayNeed[] {
  const questions = items.filter(item => (item.heldCards ?? 0) > 0)
    .sort((a, b) => b.heldCards! - a.heldCards!)
    .map((item): TodayNeed => ({
      id: item.occurrenceId, title: item.title, occurrenceId: item.occurrenceId, link: { page: 'decide', subPath: [item.occurrenceId] },
      why: `${cards(item.heldCards!)} ${item.heldCards === 1 ? 'waits' : 'wait'} for it. `
        + `Open for ${duration(Math.max(0, Math.floor((now.getTime() - Date.parse(item.waitingSince)) / 60_000)))}.`,
    }));
  const permission = team && permissionNeed(team, now);
  // The end of the permission stops everybody, so it always has a place among the shown ones.
  return permission ? [...questions.slice(0, MAX_NEEDS - 1), permission, ...questions.slice(MAX_NEEDS - 1)] : questions;
}

export function shownNeeds(needs: readonly TodayNeed[]): readonly TodayNeed[] {
  return needs.slice(0, MAX_NEEDS);
}

/** The link below the questions: "16 other decisions can wait". Null when nothing else is open. */
export function otherDecisions(open: number, needs: readonly TodayNeed[]): string | null {
  const urgent = needs.slice(MAX_NEEDS).filter(need => need.occurrenceId !== null).length;
  const calm = open - needs.filter(need => need.occurrenceId !== null).length;
  const waiting = `${calm} other ${calm === 1 ? 'decision' : 'decisions'} can wait`;
  if (urgent > 0) return `${urgent} more ${urgent === 1 ? 'decision needs' : 'decisions need'} you${calm > 0 ? `, ${waiting}` : ''}`;
  return calm > 0 ? waiting : null;
}

export interface TodayFacts {
  readonly needs: number;
  /** A source has not answered yet and has nothing to show. */
  readonly loading: boolean;
  /** A source has nothing to show, or its answer is not complete. */
  readonly incomplete: boolean;
  /** The last refresh of a source failed, so its answer is an earlier one. */
  readonly stale: boolean;
  readonly now: NowResponse | null;
}

function brokenText(now: NowResponse | null): string | null {
  return now?.health?.state === 'broken' ? now.health.problems[0]?.text ?? 'Something is broken.' : null;
}

function needText(needs: number): string {
  return `${numberWord(needs)} ${needs === 1 ? 'thing needs' : 'things need'} you today`;
}

/** The answer to "does anything need me today?"; null while nobody knows yet. */
export function headline(facts: TodayFacts): string | null {
  const broken = brokenText(facts.now);
  if (broken) return broken.replace(/\.$/, '');
  if (facts.needs > 0) return needText(facts.needs);
  if (facts.loading) return null;
  if (facts.incomplete) return 'Not everything could be checked';
  return facts.stale ? 'Nothing needed you at the last check' : 'Nothing needs you today';
}

/** The cards finished after the last visit; null when no answer after it tells. */
function finishedSince(days: readonly NowDay[], seen: NonNullable<TodaySeen['day']>): { count: number; week: boolean } {
  const first = days.findIndex(day => day.date === seen.date);
  const count = days.slice(Math.max(0, first)).reduce((sum, day) => sum + day.finished, 0);
  return first < 0 ? { count, week: true } : { count: Math.max(0, count - seen.finished), week: false };
}

/** The line below the headline: the rest of the Studio, and the finished cards. */
export function leadText(facts: TodayFacts, before: TodaySeen | null | undefined, nowAt: number | null, clock: Date): string {
  const { now, needs } = facts;
  if (!now) return '';
  const parts: string[] = [];
  if (brokenText(now)) {
    if (needs > 0) parts.push(`${needText(needs)}.`);
  } else if (now.health?.problems.length) parts.push(now.health.problems[0].text);
  else if (!now.health || now.unavailable.includes('health')) parts.push('Some checks do not answer.');
  else if (!facts.stale) parts.push(needs > 0 ? 'Everything else runs.' : 'Everything runs.');

  const count = (value: number) => `${value === 0 ? 'No card was' : value === 1 ? '1 card was' : `${value} cards were`} finished`;
  if (!now.days?.length) parts.push('The number of finished cards is not available right now.');
  else if (before === null) parts.push(`${count(now.days[now.days.length - 1].finished)} today.`);
  else if (before?.day && nowAt !== null && nowAt > before.day.at) {
    const finished = finishedSince(now.days, before.day);
    parts.push(finished.week ? `${count(finished.count)} in the last 7 days.` : `${count(finished.count)} since ${since(before.day.at, clock)}.`);
  }
  return parts.join(' ');
}

export interface TodayChange {
  readonly id: string;
  readonly text: string;
  readonly link: PhoneLink;
  /** The member whose face stands beside it. */
  readonly member: { readonly role: string; readonly name: string } | null;
}

export interface ChangeSources {
  readonly now: NowResponse | null;
  readonly team: TeamBrief | null;
  readonly documents: readonly ReadingItem[];
}

/** What is new since the last visit: a version, documents, steps of goals and results of members, at most three. */
export function todayChanges({ now, team, documents }: ChangeSources, before: TodaySeen): readonly TodayChange[] {
  const changes: TodayChange[] = [];
  const isNew = (source: TodaySource, at: string) => Date.parse(at) > (before.read[source] ?? before.at);
  const version = now?.version;
  if (version?.switchedAt && isNew('now', version.switchedAt))
    changes.push({ id: 'version', member: null, link: { page: 'now', subPath: [] },
      text: `${versionName(version.name) ?? 'A new version'} is live${version.healthy === false ? ' and has a problem' : ''}.` });

  const fresh = documents.filter(item => item.source === 'document' && item.current && isNew('documents', item.updatedAt));
  if (fresh.length === 1) changes.push({ id: 'documents', member: null, link: { page: 'read', subPath: fresh[0].path }, text: `New document: ${fresh[0].title}` });
  else if (fresh.length > 1) changes.push({ id: 'documents', member: null, link: { page: 'read', subPath: [] }, text: `${numberWord(fresh.length)} new documents are ready.` });

  for (const goal of team?.goals ?? []) {
    const seen = before.steps?.[goalId(goal)];
    const steps = goal.stepsDone ?? 0;
    if (goal.kind === 'goal' && seen !== undefined && steps > seen)
      changes.push({ id: `goal|${goalId(goal)}`, member: null, link: { page: 'team', subPath: ['goal', goal.project, goal.key] },
        text: `${goal.title}: ${steps} of ${goal.steps} steps are finished.` });
  }
  for (const [index, result] of (team?.activity ?? []).entries()) {
    if (!isNew('team', result.at)) continue;
    const member = team!.members.find(candidate => candidate.id === result.member);
    changes.push({ id: `result|${index}`, text: member ? `${member.name}: ${result.text}` : result.text,
      member: member ? { role: roleId(member.role), name: member.name } : null,
      link: (result.target && targetPath(result.target)) ?? { page: 'team', subPath: member ? ['member', member.id] : [] } });
  }
  return changes.slice(0, MAX_CHANGES);
}

const RUNNING_GOALS = ['running', 'waiting-for-owner', 'at-risk', 'stalled'];

export function todayGoals(brief: TeamBrief) {
  const rows = brief.goals.filter(goal => goal.kind === 'goal' && RUNNING_GOALS.includes(goal.state)).map(goal => ({
    id: goalId(goal), title: goal.title, state: goalState(goal, brief.team.canRenew), text: goalProgress(goal), path: ['goal', goal.project, goal.key],
  }));
  const onTrack = brief.goals.filter(goal => goal.kind === 'goal' && goal.state === 'running').length;
  return { rows, heading: rows.length > 0 ? `Your goals: ${onTrack} of ${rows.length} on track` : 'Your goals' };
}

/** The line about Operations. */
export function operationsLine(now: NowResponse, stale: boolean): { tone: StatusTone; label: string; text: string; calm: boolean } {
  const [worst] = now.health?.problems ?? [];
  const unknown = !now.health || now.unavailable.includes('health');
  const running = now.counts ? `${cards(now.counts.running)} ${now.counts.running === 1 ? 'is' : 'are'} in work.` : '';
  const version = versionName(now.version?.name ?? null);
  const text = [running, version && `${version} is live.`].filter(Boolean).join(' ');
  if (worst) return { tone: worst.level === 'broken' ? 'danger' : 'warning', label: worst.text, text, calm: false };
  if (unknown) return { tone: 'neutral', label: 'Some checks do not answer', text, calm: false };
  return stale ? { tone: 'neutral', label: 'Everything ran at the last check', text, calm: true }
    : { tone: 'success', label: 'Everything runs', text, calm: true };
}

/** One state for the line at the top: the oldest answer among the ones that are not fresh. */
export function joinedState(states: readonly MobilePageState[]): MobilePageState {
  const shown = states.filter(state => state.at !== null);
  const old = shown.filter(state => state.failed || state.fromCopy);
  const from = old.length > 0 ? old : shown;
  return {
    at: from.length > 0 ? Math.min(...from.map(state => state.at!)) : null,
    fromCopy: old.some(state => state.fromCopy), failed: old.some(state => state.failed),
  };
}
