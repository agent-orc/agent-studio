/** One row of the stored list "where the time goes"; the fields are those of docs/operations/improvements.md. */
export interface ImprovementLoss {
  readonly key: string;
  readonly label: string;
  readonly group: 'run' | 'wait' | 'rework';
  readonly hours: number;
  readonly minutesPerCard: number | null;
  readonly minutesPerCardBefore: number | null;
  readonly changePercent: number | null;
  readonly examples: readonly string[];
}

/** `GET /api/projects/{projectName}/improvements/losses`; `day` is null while the project has no list. */
export interface ImprovementLossList {
  readonly day: string | null;
  /** Null in lists stored before AGT-5423. */
  readonly finishedCards: number | null;
  readonly losses: readonly ImprovementLoss[];
  readonly overlapNote: string;
}

export type ImprovementOutcome = 'better' | 'worse' | 'no-visible-effect' | 'not-attributable';

/** The decision after a closed check (AGT-5598); the fields are those of docs/operations/improvements.md. */
export interface ImprovementLesson {
  readonly decision: 'standard' | 'taken-back' | 'try-other';
  readonly reason: string;
  /** Set for the decision `standard` only. */
  readonly standardText: string | null;
  readonly documentPath: string | null;
  readonly followUpCard: string | null;
}

/** One card of `GET /api/projects/{projectName}/improvements`. */
export interface ImprovementCard {
  readonly key: string;
  readonly title: string;
  readonly label: string;
  readonly startMinutesPerCard: number | null;
  readonly targetMinutesPerCard: number;
  readonly liveSince: string | null;
  readonly state: 'planned' | 'measuring' | 'closed';
  readonly outcome: ImprovementOutcome | null;
  /** The value the outcome compares with; the start value is older when the target was set earlier. */
  readonly beforeMinutesPerCard: number | null;
  readonly afterMinutesPerCard: number | null;
  readonly reason: string | null;
  readonly summary: string | null;
  readonly lesson: ImprovementLesson | null;
}

export interface ImprovementCardsResponse {
  readonly cards: readonly ImprovementCard[];
}

export type MissedFaultReasonKey = 'not-selected-rule-test' | 'not-selected' | 'selected-and-green' | 'unknown';

/** One fault of the full check that the tests of its causing card did not find. */
export interface MissedFault {
  readonly test: string;
  /** Null when no card is attributed. */
  readonly cardKey: string | null;
  readonly reviewId: string | null;
  readonly runId: string;
  readonly redAtUtc: string;
  /** Hours between the integration and the red run; null when the merge time is not known. */
  readonly hoursToRed: number | null;
}

interface MissedFaultReason {
  readonly reason: MissedFaultReasonKey;
  readonly count: number;
  readonly faults: readonly MissedFault[];
}

/** `GET /api/projects/{projectName}/improvements/missed-faults`; it always holds all four reasons. */
export interface MissedFaultList {
  readonly days: number;
  readonly total: number;
  readonly reasons: readonly MissedFaultReason[];
}
