import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { ImprovementCard, ImprovementLesson } from '../../models/improvements.model';
import { figure } from '../improvements-page/improvements-format';

/** A card summary often tells the fault first and then starts the change with one of these words. */
const CHANGE_START = /^(After this card|With this card|This card)\b/;

/**
 * The sentences of a card summary for the steps Cause and Proposal. A sentence that starts with
 * "After this card" is the proposal, and the text before it the cause. Any other summary follows the
 * card-writing guide: the first sentence says what is delivered, the second one why.
 */
export function causeAndProposal(summary: string | null): { readonly cause: string | null; readonly proposal: string | null } {
  const sentences = (summary ?? '').trim().split(/(?<=[.!?])\s+(?=[A-Z])/).filter(Boolean);
  const change = sentences.findIndex(sentence => CHANGE_START.test(sentence));
  return change > 0
    ? { cause: sentences.slice(0, change).join(' '), proposal: sentences[change] }
    : { cause: sentences[1] ?? null, proposal: sentences[0] ?? null };
}

export interface ResultBar {
  readonly label: 'Before' | 'After';
  /** Null when that week has no value. */
  readonly value: string | null;
  readonly share: number;
}

/** The two measured weeks as bars on one scale, or none before the check closed or without any value. */
export function resultBars({ beforeMinutesPerCard: before, afterMinutesPerCard: after }: ImprovementCard): readonly ResultBar[] {
  if (before === null && after === null) return [];
  const largest = Math.max(before ?? 0, after ?? 0) || 1;
  const bar = (label: ResultBar['label'], value: number | null): ResultBar =>
    ({ label, value: value === null ? null : `${figure(value)} min`, share: (value ?? 0) / largest * 100 });
  return [bar('Before', before), bar('After', after)];
}

/** A decision is settled, so none of them uses a warning or danger tone (DR-15). */
const DECISIONS: Readonly<Record<ImprovementLesson['decision'], { readonly label: string; readonly tone: StatusTone }>> = {
  standard: { label: 'Kept as the standard', tone: 'success' },
  'taken-back': { label: 'Taken back', tone: 'neutral' },
  'try-other': { label: 'Try something else', tone: 'neutral' },
};

export function decisionBadge(lesson: ImprovementLesson | null): { readonly label: string; readonly tone: StatusTone } | null {
  return lesson && DECISIONS[lesson.decision];
}
