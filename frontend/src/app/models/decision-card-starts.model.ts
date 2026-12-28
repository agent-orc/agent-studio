import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { laneName } from './lane-presentation';
import { TaskState } from './task.model';
import type { DecisionCardStart, DecisionCardStarts, DocumentOptionCard } from './project-docs.model';

/** What a confirmed answer did to its cards, in the order a person reads it. */
const GROUPS: readonly { status: DecisionCardStart['status']; label: string; tone: StatusTone }[] = [
  { status: 'started', label: 'Started', tone: 'success' },
  { status: 'returned', label: `Back to ${laneName(TaskState.Preparation)}`, tone: 'neutral' },
  { status: 'already-ready', label: `Already in ${laneName(TaskState.Ready)}`, tone: 'neutral' },
  { status: 'already-running', label: 'Already running', tone: 'info' },
  { status: 'already-finished', label: 'Already finished', tone: 'neutral' },
  { status: 'refused', label: 'Not moved', tone: 'warning' },
];

/** `AGT-12 Export job`; the key alone when the project has no such card. */
export function cardName(card: Pick<DocumentOptionCard, 'key' | 'title'>): string {
  return card.title ? `${card.key} ${card.title}` : card.key;
}

/** One card's result, with its lane when the label does not name it, and the reason when there is one. */
export function cardStartText(card: DecisionCardStart): string {
  const label = GROUPS.find(group => group.status === card.status)?.label ?? card.status;
  const lane = !card.lane ? '' : card.status === 'started' ? `, now in ${laneName(card.lane)}`
    : card.status === 'already-running' ? ` (${laneName(card.lane)})` : '';
  return card.reason ? `${label}${lane}. ${card.reason}` : `${label}${lane}`;
}

/** The tone of one card's result; only a card that did not move asks for attention. */
export function cardStartTone(card: DecisionCardStart): StatusTone {
  return GROUPS.find(group => group.status === card.status)?.tone ?? 'neutral';
}

/** The result of all answers for a one-line message; empty when no answer names a card. */
export function cardStartSummary(starts: DecisionCardStarts | null | undefined): string {
  const cards = (starts?.answers ?? []).flatMap(answer => answer.cards);
  const parts = GROUPS.flatMap(({ status, label }) => {
    const named = cards.filter(card => card.status === status)
      .map(card => status === 'refused' && card.reason && starts?.movesAllowed ? `${card.key} (${card.reason})` : card.key);
    return named.length ? [`${label}: ${named.join(', ')}.`] : [];
  });
  return [starts?.message, ...parts].filter(Boolean).join(' ');
}
