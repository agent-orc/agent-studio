import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { NowDay, NowResponse, NowRunningCard, NowStep, NowStepId, NowSubscription, NowSureness, NowVersion } from './now.model';

/** The steps of a card in their order; the fourth segment of the strip is the finished card. */
export const NOW_STEPS: readonly NowStepId[] = ['coding', 'review', 'merge'];

const STEP_NAMES: Readonly<Record<NowStepId, string>> = { coding: 'Coding', review: 'Review', merge: 'Merge' };
const PROVIDER_NAMES: Readonly<Record<string, string>> = { claude: 'Claude', codex: 'Codex', gemini: 'Gemini' };

export interface NowDayView {
  readonly date: string;
  readonly short: string;
  readonly today: boolean;
  /** Height of the bar relative to the best day. */
  readonly percent: number;
  /** The sentence for a screen reader, for example "Saturday: 9 cards finished". */
  readonly text: string;
  readonly finished: number;
  /** "today" or "on Saturday", beside the number. */
  readonly when: string;
}

export interface NowStepView {
  readonly name: string;
  readonly text: string;
}

function count(value: number, unit: string): string {
  return `${value} ${unit}${value === 1 ? '' : 's'}`;
}

/** "24 minutes", "3 hours", "2 days". */
export function duration(minutes: number): string {
  if (minutes < 1) return 'less than a minute';
  if (minutes < 120) return count(minutes, 'minute');
  const hours = Math.floor(minutes / 60);
  return hours < 48 ? count(hours, 'hour') : count(Math.floor(hours / 24), 'day');
}

/** How old the data is: "just now" or "3 minutes ago". */
export function age(milliseconds: number): string {
  const minutes = Math.floor(milliseconds / 60_000);
  return minutes < 1 ? 'just now' : `${duration(minutes)} ago`;
}

export function providerName(provider: string): string {
  return PROVIDER_NAMES[provider] ?? provider.charAt(0).toUpperCase() + provider.slice(1);
}

export function workLine(card: NowRunningCard): string {
  const step = STEP_NAMES[card.step];
  return card.minutes === null ? step : `${step} for ${duration(card.minutes)}`;
}

/** "4 cards are in review." */
export function reviewLine(inReview: number | null): string {
  if (inReview === null) return 'Not available right now.';
  if (inReview === 0) return 'No card is in review.';
  return inReview === 1 ? '1 card is in review.' : `${inReview} cards are in review.`;
}

export function recoveryLine(recoveries: number | null): string {
  if (recoveries === null) return 'Not available right now.';
  if (recoveries === 0) return 'Nothing to recover.';
  return `${count(recoveries, 'unsaved change')} found after a restart. Decide on a computer, in the status bar of the full Studio.`;
}

export function dayViews(days: readonly NowDay[]): NowDayView[] {
  const best = Math.max(1, ...days.map(day => day.finished));
  return days.map((day, index) => {
    const today = index === days.length - 1;
    // The date is already local to the workspace, so it is formatted without a second shift.
    const date = new Date(`${day.date}T12:00:00Z`);
    const name = (weekday: 'short' | 'long') => new Intl.DateTimeFormat('en-GB', { weekday, timeZone: 'UTC' }).format(date);
    return {
      date: day.date, today,
      short: today ? 'Today' : name('short'),
      percent: Math.round(day.finished / best * 100),
      finished: day.finished, when: today ? 'today' : `on ${name('long')}`,
      text: `${today ? 'Today' : name('long')}: ${count(day.finished, 'card')} finished`,
    };
  });
}

function parts(at: Date, timeZone: string, options: Intl.DateTimeFormatOptions): string {
  return new Intl.DateTimeFormat('en-GB', { timeZone, ...options }).format(at);
}

function time(at: Date, timeZone: string): string {
  return parts(at, timeZone, { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
}

function sameDay(left: Date, right: Date, timeZone: string): boolean {
  const day = (at: Date) => parts(at, timeZone, { year: 'numeric', month: '2-digit', day: '2-digit' });
  return day(left) === day(right);
}

/** "13:00" today, "Tuesday, 13:00" within a week, otherwise "3 December, 13:00". */
export function moment(value: string, now: Date, timeZone: string): string {
  const at = new Date(value);
  if (sameDay(at, now, timeZone)) return time(at, timeZone);
  const near = Math.abs(at.getTime() - now.getTime()) < 6.5 * 86_400_000;
  const day = parts(at, timeZone, near ? { weekday: 'long' } : { day: 'numeric', month: 'long' });
  return `${day}, ${time(at, timeZone)}`;
}

export function resetLine(subscription: NowSubscription, now: Date, timeZone: string): string | null {
  if (!subscription.resetsAt) return null;
  const at = moment(subscription.resetsAt, now, timeZone);
  return at.includes(',') ? `Starts again on ${at}` : `Starts again today at ${at}`;
}

export function versionLine(version: NowVersion, now: Date, timeZone: string): string | null {
  if (!version.switchedAt) return null;
  const at = moment(version.switchedAt, now, timeZone);
  return at.includes(',') ? `live since ${at}` : `live since today, ${at}`;
}

/** "97 % sure" or "90 % sure, estimate": no fault that the full check would find is live. */
export function surenessLine(row: NowSureness): string {
  if (row.percent === null) return 'Not counted yet';
  return `${row.percent} % sure${row.estimate ? ', estimate' : ''}`;
}

/** "3 open changes. Last full check today at 09:15." */
export function openChangesLine(row: NowSureness, now: Date, timeZone: string): string {
  const open = row.open === 0 ? 'No open change' : count(row.open, 'open change');
  if (!row.lastFullCheckAt) return `${open}. No full check yet.`;
  const at = moment(row.lastFullCheckAt, now, timeZone);
  return `${open}. Last full check ${at.includes(',') ? `on ${at}` : `today at ${at}`}.`;
}

function stepText(step: NowStep, now: Date, timeZone: string): string {
  const start = step.startedAt ? moment(step.startedAt, now, timeZone) : null;
  if (!step.endedAt) return start ? `Runs since ${start}` : 'Runs now';
  const end = moment(step.endedAt, now, timeZone);
  return start ? `${start} to ${end}` : `Done at ${end}`;
}

/** Every step of the card: the past ones with their times, the running one, and the ones that follow. */
export function stepViews(card: NowRunningCard, now: Date, timeZone: string): NowStepView[] {
  return NOW_STEPS.map(id => {
    const step = card.steps.find(candidate => candidate.step === id);
    return { name: STEP_NAMES[id], text: step ? stepText(step, now, timeZone) : 'Comes next' };
  });
}

/** The heading of Operations. `stale` is true when the answer could not be refreshed. */
export function technologyTitle(now: NowResponse, stale: boolean): string {
  const state = now.health?.state;
  if (state === 'broken') return 'Something is broken';
  if (state === 'slow') return 'Something is slow';
  if (!now.health || now.unavailable.includes('health')) return 'Some checks do not answer';
  return stale ? 'The technology worked at the last check' : 'The technology works';
}

export interface TechnologyRow {
  readonly name: string;
  readonly tone: StatusTone;
  readonly text: string;
}

function studioRow(now: NowResponse, clock: Date): TechnologyRow {
  const { version } = now;
  if (!version) return { name: 'Studio', tone: 'neutral', text: 'The version is not available right now' };
  const text = [versionName(version.name) ?? 'Current version', versionLine(version, clock, now.timeZone)].filter(Boolean).join(', ');
  return version.healthy === false ? { name: 'Studio', tone: 'danger', text: `${text}. It has a problem` }
    : { name: 'Studio', tone: version.healthy ? 'success' : 'neutral', text };
}

function providersRow(now: NowResponse): TechnologyRow {
  const name = 'Connection to the providers';
  if (!now.subscriptions) return { name, tone: 'neutral', text: 'Not available right now' };
  const names = now.subscriptions.map(row => providerName(row.provider));
  if (names.length === 0) return { name, tone: 'neutral', text: 'Not measured' };
  return { name, tone: 'success', text: `${names.join(' and ')} ${names.length === 1 ? 'answers' : 'answer'}` };
}

/** What the technology is made of. The server counts neither websites nor the free space, so both rows say that. */
export function technologyRows(now: NowResponse, clock: Date): readonly TechnologyRow[] {
  return [
    { name: 'Websites', tone: 'neutral', text: 'Not measured' }, studioRow(now, clock),
    { name: 'Test server', tone: 'neutral', text: 'Not measured' }, providersRow(now),
  ];
}

/** Below the three numbers of the work. `held` counts the cards that wait for an open decision; null while nobody knows. */
export function waitingLine(waiting: number | null, held: number | null): string | null {
  if (!waiting) return null;
  if (held === null) return 'A line is normal. How many cards wait for a decision is not available right now.';
  if (held === 0) return 'A line is normal. No card waits for a decision from you.';
  const cards = `${held} ${held === 1 ? 'card waits' : 'cards wait'} for a decision from you`;
  // A card can wait for two decisions, or outside the line; then the numbers do not belong together.
  return held >= waiting ? `A line is normal. ${cards}.`
    : `A line is normal. ${held} of the ${waiting} cards ${held === 1 ? 'waits' : 'wait'} for a decision from you, the others for a free place.`;
}

/** "Version 96"; the server's name can carry the word already. */
export function versionName(name: string | null): string | null {
  return name && (/^version\b/i.test(name) ? name : `Version ${name}`);
}
