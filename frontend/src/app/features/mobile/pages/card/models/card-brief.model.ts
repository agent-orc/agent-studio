import type { CardStep } from '../../../models/card-steps';

/** Wire shape of `GET /api/operator/cards/{key}/brief`; the contract is in `docs/operations/operator-api.md`. */
export interface CardBrief {
  readonly at: string;
  readonly timeZone: string;
  readonly key: string;
  readonly title: string;
  readonly project: string;
  readonly state: CardBriefState;
  /** Somebody works on the card now. */
  readonly running: boolean;
  readonly summary?: string | null;
  readonly steps: readonly CardStep[];
  readonly waitsFor: readonly CardBriefWait[];
  readonly result?: string | null;
  /** Addresses of the first result pictures. */
  readonly pictures: readonly string[];
  readonly pictureCount: number;
  readonly version?: CardBriefVersion | null;
  /** Names of the parts that could not be read. */
  readonly unavailable: readonly string[];
}

export type CardBriefState =
  'not-started' | 'in-line' | 'in-work' | 'in-review' | 'waits-for-person' | 'stuck' | 'finished' | 'live' | 'closed' | 'waits-for-release';

/** A card that has to be done first; all three are missing when this person may not open it. */
export interface CardBriefWait {
  readonly key?: string | null;
  readonly title?: string | null;
  readonly state?: CardBriefState | null;
}

export interface CardBriefVersion {
  readonly name?: string | null;
  readonly liveSince: string;
}
