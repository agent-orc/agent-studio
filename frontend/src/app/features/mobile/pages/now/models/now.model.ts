/** Wire shape of `GET /api/operator/now`; the contract is in `docs/operations/operator-api.md`. */
export interface NowResponse {
  readonly at: string;
  readonly timeZone: string;
  readonly health: NowHealth | null;
  readonly counts: NowCounts | null;
  readonly days: readonly NowDay[] | null;
  readonly running: readonly NowRunningCard[] | null;
  readonly version: NowVersion | null;
  readonly subscriptions: readonly NowSubscription[] | null;
  /** Changes found after a crash that wait for a person; null when this person may not see them. */
  readonly recoveries?: number | null;
  /** Names of the parts that could not be read. */
  readonly unavailable: readonly string[];
}

interface NowHealth {
  readonly state: 'good' | 'slow' | 'broken';
  readonly problems: readonly NowProblem[];
}

interface NowProblem {
  readonly level: 'slow' | 'broken';
  readonly text: string;
  /** Hash address of the Studio page that helps. */
  readonly target: string;
}

interface NowCounts {
  readonly running: number;
  readonly waiting: number;
  readonly inReview: number;
  readonly finishedToday: number | null;
}

export interface NowDay {
  /** Local date of the workspace, `yyyy-MM-dd`. The last day is today. */
  readonly date: string;
  readonly finished: number;
}

export type NowStepId = 'coding' | 'review' | 'merge';

export interface NowStep {
  readonly step: NowStepId;
  readonly startedAt: string | null;
  readonly endedAt: string | null;
}

export interface NowRunningCard {
  readonly key: string;
  readonly title: string;
  readonly project: string;
  readonly step: NowStepId;
  readonly minutes: number | null;
  readonly steps: readonly NowStep[];
  readonly summary?: string;
}

export interface NowVersion {
  readonly name: string | null;
  readonly switchedAt: string | null;
  readonly healthy: boolean | null;
}

export interface NowSubscription {
  readonly provider: string;
  readonly usedPercent: number;
  readonly resetsAt: string | null;
}
