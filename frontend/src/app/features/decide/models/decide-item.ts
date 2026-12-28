import type { DecisionProgressStep } from '../../../models/project-docs.model';
import { attentionAge } from '../../operator-attention';

export type DecideGroup = 'questions' | 'accept' | 'stuck';

/** One waiting item of `GET /api/operator/attention/brief`. */
export interface DecideItem {
  readonly occurrenceId: string;
  /** `record` names a decision record; the other kinds select a detail of the attention list. */
  readonly subjectKind: 'card' | 'attention' | 'dossier' | 'record';
  readonly subjectKey: string;
  readonly group: DecideGroup;
  readonly title: string;
  readonly shortText: string;
  readonly waitingSince: string;
  readonly project?: string;
  readonly projectName?: string;
  readonly cardKey?: string;
  readonly decisionId?: string;
  readonly heldCards?: number;
  readonly choices?: number;
  readonly recommended?: string;
  /** When the answer is due; midnight UTC stands for the whole day. */
  readonly dueAt?: string;
  /** One short sentence that says where `dueAt` comes from. */
  readonly dueReason?: string;
  /** AGT-5490: why this finished card waits for the Owner; only the Owner receives it. */
  readonly ownerReason?: DecideOwnerReason;
}

interface DecideOwnerReason {
  readonly sentence: string;
  /** False while the card has an open question; then the phone only opens the card. */
  readonly selectable: boolean;
  /** The page of a later green full check that contains the delivery. */
  readonly checkHref?: string | null;
}

/** The sentence beside `checkHref`; the server only sends the page when it is true. */
export const OWNER_CHECK_TEXT = 'A later full check with this change was green.';

/** The items a walk goes through together: one group, and the cards only the Owner may accept on their own. */
export function sameWalk(a: DecideItem, b: DecideItem): boolean {
  return a.group === b.group && !a.ownerReason === !b.ownerReason;
}

/** An answer of the last seven days with the step its cards have reached (AGT-5557). It waits for nobody. */
export interface DecideAnswered {
  readonly id: string;
  readonly project: string;
  readonly projectName: string;
  readonly title: string;
  readonly answer: string;
  readonly answeredAt: string;
  readonly step: DecisionProgressStep;
}

export interface DecideAnswer {
  readonly items: readonly DecideItem[];
  /** The newest first; absent in a copy from before AGT-5557. */
  readonly answers?: readonly DecideAnswered[];
  /** Projects and documents the server could not read for this answer. */
  readonly unread: number;
}

/** The answer of the server, or null when it is not a list of waiting items. */
export function readDecideAnswer(value: unknown): DecideAnswer | null {
  const answer = value as Partial<DecideAnswer> | null;
  if (!answer || !Array.isArray(answer.items)) return null;
  return { items: answer.items as DecideItem[], unread: answer.unread ?? 0, ...(Array.isArray(answer.answers) ? { answers: answer.answers } : {}) };
}

/** "waiting 2 h", or "new" in the first minute. */
export function waitingText(item: DecideItem, nowMs: number): string {
  const age = attentionAge(item.waitingSince, nowMs);
  return !age ? '' : age === 'just now' ? 'new' : 'waiting ' + age;
}

/** "holds 3 cards", or an empty text when no other card waits. */
export function heldText(item: DecideItem): string {
  const held = item.heldCards ?? 0;
  return held === 0 ? '' : held === 1 ? 'holds 1 card' : `holds ${held} cards`;
}

export function countText(count: number, one: string, many: string): string {
  return `${count} ${count === 1 ? one : many}`;
}

export function sentenceStart(text: string): string {
  return text && text[0].toUpperCase() + text.slice(1);
}
