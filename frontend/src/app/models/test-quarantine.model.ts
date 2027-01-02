/** A card of a hold, with its lane when Studio knows the card. */
export interface TestQuarantineCard {
  key: string;
  lane?: string | null;
}

/** RT-4 state-route entry, shared by the header and project Operations. */
export interface TestQuarantine {
  id: string;
  test: string;
  card: string;
  kind: 'held' | 'report-only';
  coveringFolders: string[];
  suiteId?: string | null;
  expiresAtUtc: string;
  liftedAtUtc?: string | null;
  resolvedOn?: string | null;
  /** Only the project list names these, for active holds. */
  repairCard?: TestQuarantineCard | null;
  waitingCards?: TestQuarantineCard[];
}
