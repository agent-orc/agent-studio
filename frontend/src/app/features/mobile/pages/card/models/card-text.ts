import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { cardKeyOf, type DecideItem } from '../../../../decide';
import { CARD_STEPS, stepViews, type CardStepView } from '../../../models/card-steps';
import { count, moment } from '../../../models/moment';
import type { CardBrief, CardBriefState, CardBriefVersion } from './card-brief.model';

interface StateView {
  readonly label: string;
  readonly tone: StatusTone;
}

const STATES: Readonly<Record<CardBriefState, StateView>> = {
  'not-started': { label: 'Not started', tone: 'neutral' },
  'in-line': { label: 'Waits in line', tone: 'neutral' },
  'in-work': { label: 'In work', tone: 'running' },
  'in-review': { label: 'In review', tone: 'info' },
  'waits-for-person': { label: 'Waits for you', tone: 'warning' },
  'stuck': { label: 'Stuck', tone: 'danger' },
  'finished': { label: 'Finished', tone: 'success' },
  'live': { label: 'Live', tone: 'success' },
  'closed': { label: 'Closed', tone: 'neutral' },
  'waits-for-release': { label: 'Finished, waits for its release', tone: 'warning' },
};
const OVER: readonly CardBriefState[] = ['finished', 'live', 'closed'];

export function stateView(state: CardBriefState): StateView {
  return STATES[state];
}

/** What waits for this person at the card, a question before anything else. */
export function waitingItems(items: readonly DecideItem[], key: string): readonly DecideItem[] {
  return items.filter(item => cardKeyOf(item)?.toUpperCase() === key.toUpperCase())
    .sort((a, b) => Number(b.group === 'questions') - Number(a.group === 'questions'));
}

/** The state of the card for this person: an open question holds a card that is not done and not stuck. */
export function shownState(card: CardBrief, waiting: readonly DecideItem[]): StateView {
  const asked = waiting.some(item => item.group !== 'stuck') && card.state !== 'stuck' && !OVER.includes(card.state);
  return stateView(asked ? 'waits-for-person' : card.state);
}

export function progress(card: CardBrief, now: Date): readonly CardStepView[] {
  return stepViews(CARD_STEPS, { steps: card.steps, running: card.running, over: OVER.includes(card.state) }, now, card.timeZone);
}

/** The result, a sentence that says why it is missing, or null while there cannot be one yet. */
export function resultText(card: CardBrief): string | null {
  if (card.result) return card.result;
  if (card.unavailable.includes('result')) return 'Not available right now.';
  return card.state === 'finished' || card.state === 'live' ? 'Nobody wrote down a result.' : null;
}

/** "And 3 more pictures in the full Studio." */
export function morePictures(card: CardBrief): string | null {
  const more = card.pictureCount - card.pictures.length;
  return more > 0 ? `And ${more} more ${more === 1 ? 'picture' : 'pictures'} in the full Studio.` : null;
}

export function liveLine(version: CardBriefVersion, now: Date, timeZone: string): string {
  const at = moment(version.liveSince, now, timeZone);
  return at.includes(',') ? `Live since ${at}` : `Live since today, ${at}`;
}

export function moreQuestions(waiting: readonly DecideItem[]): string | null {
  return waiting.length > 1 ? `${count(waiting.length - 1, 'more point')} of this card ${waiting.length === 2 ? 'waits' : 'wait'} on Decide.` : null;
}
