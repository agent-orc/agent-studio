/** Where the time of a card went (AGT-5866). Mirrors backend `CardPhaseTimes`. */
export type CardPhase = 'building' | 'review' | 'waiting' | 'waits-for-you';

export interface CardPhaseSpan {
  phase: CardPhase;
  from: string;
  to: string;
}

export interface CardPhaseTimes {
  from: string;
  to: string;
  /** True while the card is not accepted; `to` is then the time of the read. */
  open: boolean;
  seconds: number;
  /** One total per phase; together they equal `seconds`. */
  totals: { phase: CardPhase; seconds: number }[];
  spans: CardPhaseSpan[];
}
