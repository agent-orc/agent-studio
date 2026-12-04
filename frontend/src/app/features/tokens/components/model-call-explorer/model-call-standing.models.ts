import { CallProvenance, CallTotals, ScopeFilters } from './model-call-explorer.models';

export type StandingView = 'explorer' | 'pipeline' | 'lifecycle';

export interface StandingScope {
  project: string;
  fromMs: number;
  untilMs: number;
  card?: string;
  filters: ScopeFilters;
  snapshot?: string;
}

export interface StandingEvidence {
  snapshot: string;
  detailFromMs: number;
  totals: CallTotals;
  providerPoints: { unit: string; amount: number; calls: number }[];
  rows: StandingRow[];
  other: CallTotals | null;
  evidenceTruncated: boolean;
  captureGaps?: { host: string; fromMs: number; untilMs: number | null }[];
}

export interface StandingExample {
  card: string;
  run: number;
  response: string;
  kind: string;
}

export interface StandingRow {
  host: string;
  step: string;
  firstMs: number;
  lastMs: number;
  totals?: CallTotals;
  example?: StandingExample;
  provenance?: CallProvenance;
  source?: string;
  executions?: number | null;
  processIntervals?: number | null;
  processMs?: number | null;
  usageGaps: number;
  unsplitReceipts: number;
  waiting?: { classifier: string; responses: number; knownTokens: number; example: StandingExample }[];
  discoveries?: string[];
  attempt?: string;
  outcome?: string;
}
