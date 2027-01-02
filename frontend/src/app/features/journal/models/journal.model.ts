import type { ImprovementLesson, ImprovementOutcome } from '../../improvements';
import type { PicturePair } from '../../screenshots';

/** The answers of `GET /api/journal` (AGT-5599); the fields are those of docs/operations/journal.md. */
export type JournalKind = 'changed' | 'learned' | 'waits';
/** One kind of entry, or all of them. */
export type JournalFilter = 'all' | JournalKind;

export interface JournalLink {
  readonly kind: 'card' | 'deploy' | 'milestone' | 'decision' | 'decision-record' | 'dossier' | 'document';
  readonly id: string;
  readonly label: string;
}

interface JournalCard {
  readonly key: string;
  readonly title: string;
}

/** What a closed check measured, in minutes per finished card. */
interface JournalResult {
  readonly label: string;
  readonly before: number | null;
  readonly after: number | null;
  readonly target: number;
  readonly outcome: ImprovementOutcome;
  readonly reason: string;
  readonly lesson: ImprovementLesson | null;
}

export interface JournalEntry {
  readonly id: string;
  readonly kind: JournalKind;
  readonly at: string;
  /** Null for a decision that belongs to no project. */
  readonly projectId: string | null;
  readonly project: string | null;
  /** At most 60 characters; the full title is the tooltip and stands in the opened entry. */
  readonly title: string;
  readonly fullTitle: string;
  /** At most 120 characters; null when the source has no summary. */
  readonly sentence: string | null;
  readonly fullSentence: string | null;
  readonly responsible: string | null;
  readonly links: readonly JournalLink[];
  /** The cards of a change below the one the entry is named after. */
  readonly cards?: readonly JournalCard[];
  readonly picture?: { readonly cardKey: string; readonly pair: PicturePair };
  readonly result?: JournalResult;
  /** A quick change that was taken back after it had reached people. */
  readonly takenBack?: boolean;
}

export interface JournalStep {
  readonly id: 'fault' | 'cause' | 'proposal' | 'trial' | 'result' | 'standard';
  readonly count: number;
}

export interface JournalPage {
  readonly entries: readonly JournalEntry[];
  /** The value for `before` of the next page; null on the last one. */
  readonly next: string | null;
  /** Only on the first page. */
  readonly steps: readonly JournalStep[] | null;
  /** The sources that could not be read for this answer. */
  readonly unread: readonly string[] | null;
}
