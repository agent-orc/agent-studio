/** The cost of one card (AGT-5866). Mirrors backend `CardCostResponse`. */
export type CardCostPartKind = 'build' | 'repairs' | 'reviews';

export interface CardCostRecord {
  at: string;
  part: CardCostPartKind;
  /** Number of the coding run, in start order; null for another call. */
  run: number | null;
  step: string | null;
  model: string;
  written: number;
  newInput: number;
  readAgain: number;
  /** Cost of the shown counters; null when the model has no price. */
  costUsd: number | null;
  /** A later record holds these tokens once more, so this one does not count. */
  containedInLater: boolean;
  containsEarlier: boolean;
}

interface CardCostNeighbour {
  jobId: string;
  key: string;
  title: string;
  costUsd: number;
  /** Null when the changed lines of the card are not known. */
  costPer100LinesUsd: number | null;
  thisCard: boolean;
}

export interface CardCost {
  jobId: string;
  started: boolean;
  costUsd: number;
  /** False when a record has a model without a price. */
  costComplete: boolean;
  subscription: boolean;
  costPer100LinesUsd: number | null;
  changedLines: number | null;
  /** Together they equal `costUsd`. */
  parts: { part: CardCostPartKind; costUsd: number }[];
  records: CardCostRecord[];
  reviews: CardCostRecord[];
  reviewsCostUsd: number;
  compared: CardCostNeighbour[];
  comparedDays: number;
}
