import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { IconName } from '../../../../models/icon-name';
import type { ImprovementCard, ImprovementOutcome, MissedFault, MissedFaultReasonKey } from '../../models/improvements.model';

/** A check compares with the list of the deploy day plus eight. */
const DAYS_TO_RESULT = 8;

/** Whole numbers from ten on, one decimal below. */
export function figure(value: number): string {
  return String(Number(value.toFixed(value < 10 ? 1 : 0)));
}

/** "27 Dec" for an ISO date or time, read as its UTC day. */
export function dayLabel(iso: string, addDays = 0): string {
  const date = new Date(`${iso.slice(0, 10)}T00:00:00Z`);
  date.setUTCDate(date.getUTCDate() + addDays);
  const month = new Intl.DateTimeFormat('en-US', { month: 'short', timeZone: 'UTC' }).format(date);
  return `${date.getUTCDate()} ${month}`;
}

export interface ChangeText {
  readonly direction: 'less' | 'more' | 'none';
  readonly icon: IconName | null;
  readonly text: string;
}

/** The change to the week before; the word carries the direction next to arrow and colour. */
export function changeText(percent: number | null): ChangeText {
  if (percent === null) return { direction: 'none', icon: null, text: 'No comparison' };
  const rounded = Math.round(percent);
  if (rounded < 0) return { direction: 'less', icon: 'arrow-down', text: `${rounded} % less` };
  if (rounded > 0) return { direction: 'more', icon: 'arrow-up', text: `+${rounded} % more` };
  return { direction: 'none', icon: null, text: 'No change' };
}

/** "29 to 20 min per card" from the start value to the target. */
export function targetText(card: ImprovementCard): string {
  const target = figure(card.targetMinutesPerCard);
  return card.startMinutesPerCard === null
    ? `Target ${target} min per card` : `${figure(card.startMinutesPerCard)} to ${target} min per card`;
}

/** "29 to 18 min per card" between the two weeks the check compared. */
export function resultText({ beforeMinutesPerCard: before, afterMinutesPerCard: after }: ImprovementCard): string {
  if (before !== null && after !== null) return `${figure(before)} to ${figure(after)} min per card`;
  if (after !== null) return `${figure(after)} min per card after the deploy`;
  return before !== null ? `${figure(before)} min per card before the deploy` : 'No value per card';
}

export function waitText(card: ImprovementCard): string {
  return card.state === 'measuring' && card.liveSince
    ? `Result on ${dayLabel(card.liveSince, DAYS_TO_RESULT)}` : 'Waits for its deploy';
}

const REASONS: Readonly<Record<MissedFaultReasonKey, string>> = {
  'not-selected-rule-test': 'A rule test was not selected',
  'not-selected': 'The test was not selected',
  'selected-and-green': 'The test was selected and green',
  unknown: 'The reason is unknown',
};

export function reasonLabel(reason: MissedFaultReasonKey): string {
  return REASONS[reason] ?? reason;
}

/** "Red on 24 Dec, 3.5 h after the integration". */
export function redText({ redAtUtc, hoursToRed }: MissedFault): string {
  return `Red on ${dayLabel(redAtUtc)}` + (hoursToRed === null ? '' : `, ${figure(hoursToRed)} h after the integration`);
}

const OUTCOMES: Readonly<Record<ImprovementOutcome, { readonly label: string; readonly tone: StatusTone }>> = {
  better: { label: 'Better', tone: 'success' },
  worse: { label: 'Worse', tone: 'danger' },
  'no-visible-effect': { label: 'No visible effect', tone: 'neutral' },
  'not-attributable': { label: 'Not attributable', tone: 'warning' },
};

/** Labels and tones of the team change check, which uses the same four outcomes. */
export function outcomeBadge(outcome: ImprovementOutcome | null): { readonly label: string; readonly tone: StatusTone } {
  return (outcome && OUTCOMES[outcome]) ?? { label: 'Unknown', tone: 'neutral' };
}
