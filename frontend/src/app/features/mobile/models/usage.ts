import type { NowResponse, NowSubscription } from '../pages/now/models/now.model';
import { providerName, resetLine } from '../pages/now/models/now-text';

const WEEK_MS = 7 * 86_400_000;
/** In the first hours of a week a few percent would forecast any number. */
const FORECAST_FROM = 0.05;

/** The weekly use of one AI provider. */
export interface UsageRow {
  readonly provider: string;
  readonly name: string;
  readonly used: number;
  /** Percent of the week that is over; null without a reset time. */
  readonly over: number | null;
  /** Percent at the end of the week at this pace; null when it is too early or nothing tells the week. */
  readonly end: number | null;
  /** The use ends above 100 percent at this pace. */
  readonly high: boolean;
  readonly reset: string | null;
}

function row(subscription: NowSubscription, readAt: number, now: Date, timeZone: string): UsageRow {
  const resetsAt = subscription.resetsAt ? Date.parse(subscription.resetsAt) : NaN;
  const over = Number.isNaN(resetsAt) ? null : Math.min(1, Math.max(0, 1 - (resetsAt - readAt) / WEEK_MS));
  const end = over === null || over < FORECAST_FROM ? null : Math.round(subscription.usedPercent / over);
  return {
    provider: subscription.provider, name: providerName(subscription.provider), used: subscription.usedPercent,
    over: over === null ? null : Math.round(over * 100), end, high: (end ?? subscription.usedPercent) > 100,
    reset: resetLine(subscription, now, timeZone),
  };
}

/** The providers with a current reading. A reading whose week has ended says nothing about this week. */
export function usageRows(response: NowResponse | null, clock: number): readonly UsageRow[] {
  if (!response) return [];
  const readAt = Date.parse(response.at) || clock;
  return (response.subscriptions ?? [])
    .filter(subscription => !subscription.resetsAt || Date.parse(subscription.resetsAt) > clock)
    .map(subscription => row(subscription, readAt, new Date(clock), response.timeZone));
}

/** The text of the button for a screen reader. */
export function usageLabel(rows: readonly UsageRow[]): string {
  const parts = rows.map(({ name, used, high }) => `${name} ${used} percent${high ? ', above 100 percent at the end at this pace' : ''}`);
  return `Tokens this week: ${parts.length > 0 ? parts.join(', ') : 'Not measured'}. Show details`;
}

export function forecastText({ over, end }: UsageRow): string {
  if (over === null) return 'Nobody measured when the week ends.';
  return `${over} percent of the week is over. ${end === null ? 'It is too early for a forecast.' : `At the end: ${end} percent at this pace.`}`;
}
