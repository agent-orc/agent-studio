import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { STEP_NAMES } from '../../../models/card-steps';
import { count, duration, moment } from '../../../models/moment';
import type { NowDay, NowResponse, NowRunningCard, NowSubscription, NowSureness, NowVersion } from './now.model';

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

/** "97 % sure", "90 % sure, estimate" or "97 % sure, test runs of 23 days": no fault that the full check would find is live. */
export function surenessLine(row: NowSureness): string {
  if (row.percent === null) return 'Not counted yet';
  return `${row.percent} % sure${row.estimate ? ', estimate' : ''}${row.coveredDays ? `, test runs of ${count(row.coveredDays, 'day')}` : ''}`;
}

/** "3 open changes. Last full check today at 09:15." */
export function openChangesLine(row: NowSureness, now: Date, timeZone: string): string {
  const open = row.open === 0 ? 'No open change' : count(row.open, 'open change');
  if (!row.lastFullCheckAt) return `${open}. No full check yet.`;
  const at = moment(row.lastFullCheckAt, now, timeZone);
  return `${open}. Last full check ${at.includes(',') ? `on ${at}` : `today at ${at}`}.`;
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
  /** The row is about something that runs on a server, so it leads to the servers. */
  readonly servers?: true;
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

/**
 * What the technology is made of. The server counts no websites, so that row says it. `servers` is the state of
 * all servers in one sentence; null for a person who may not see them, who then reads that the test server is not measured.
 */
export function technologyRows(now: NowResponse, clock: Date, servers: Pick<TechnologyRow, 'tone' | 'text'> | null): readonly TechnologyRow[] {
  const websites: TechnologyRow = { name: 'Websites', tone: 'neutral', text: 'Not measured' };
  if (!servers) return [websites, studioRow(now, clock), { ...websites, name: 'Test server' }, providersRow(now)];
  return [{ ...websites, servers: true }, { ...studioRow(now, clock), servers: true }, { name: 'Servers', ...servers, servers: true }, providersRow(now)];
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
