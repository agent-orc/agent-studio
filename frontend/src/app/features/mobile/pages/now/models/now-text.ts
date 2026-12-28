import { STEP_NAMES } from '../../../models/card-steps';
import { count, duration, moment } from '../../../models/moment';
import type { NowDay, NowRunningCard, NowSubscription, NowVersion } from './now.model';

const PROVIDER_NAMES: Readonly<Record<string, string>> = { claude: 'Claude', codex: 'Codex', gemini: 'Gemini' };

export interface NowDayView {
  readonly date: string;
  readonly short: string;
  readonly today: boolean;
  /** Height of the bar relative to the best day. */
  readonly percent: number;
  /** The sentence of a tap and of a screen reader, for example "Saturday: 9 cards finished". */
  readonly text: string;
}

export function providerName(provider: string): string {
  return PROVIDER_NAMES[provider] ?? provider.charAt(0).toUpperCase() + provider.slice(1);
}

export function workLine(card: NowRunningCard): string {
  const step = STEP_NAMES[card.step];
  return `${card.minutes === null ? step : `${step} for ${duration(card.minutes)}`} · ${card.project}`;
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
  return at.includes(',') ? `Since ${at}` : `Since today, ${at}`;
}
