export interface CallTotals {
  calls: number;
  tokens: number;
  waits: number;
  statusChecks: number;
  freshInput: number;
  cachedInput: number;
  unclassifiedInput: number;
  output: number;
  pricedCalls: number;
  unpricedTokens: number;
  missingUsage: number;
  listUsd: number | null;
}

export interface CallGroup {
  key: string;
  totals: CallTotals;
  label?: string | null;
}

export interface CallRow {
  id: string;
  ordinal: number;
  happenedAtMs: number;
  kind: string;
  tokens: number | null;
  knownTokens: number | null;
  priceStatus: string;
  usageRevision?: number;
  priceRevision?: number;
  listUsd?: number | null;
}

export interface CallWindow {
  totals: CallTotals;
  groups: CallGroup[];
  other: CallTotals | null;
  responses: CallRow[];
  nextCursor: string | null;
  oneShotCoverage?: { turnReceipts: number; usageGaps: number; sessionReceipts?: number } | null;
  explorer?: {
    snapshot: string;
    detailFromMs: number;
    atomMs: number;
    series: CallSeriesPoint[];
    providerPoints: { unit: string; amount: number; calls: number }[];
    callsWithPoints: number;
  };
}

export interface CallDetail {
  id: string;
  priceRevision?: number;
  pricingFacts?: { providerPoints?: { amount: number; unit: string }; requestStartedAtMs?: number };
  liveSource?: { hostId: string; runId: string; provenance?: CallProvenance };

  ordinal: number;
  happenedAtMs: number;
  timestampBasis: string;
  usageBasis: string;
  linkBasis: string;
  kind: string;
  classifier: string | null;
  model: string | null;
  reasoningLevel: string | null;
  serviceTier: string | null;
  promptTokens: number | null;
  freshInput: number | null;
  cachedInput: number | null;
  output: number | null;
  reasoning: number | null;
  priceStatus: string;
  listUsd: number | null;
  price: {
    catalogRevision: string;
    dateBasis: string;
    validFrom: string;
    source: string | null;
    inputPerMillion: number;
    cacheReadPerMillion: number;
    outputPerMillion: number;
    inputUsd: number;
    cacheReadUsd: number;
    cacheWriteUsd?: number;
    outputUsd: number;
    evidenceUrl?: string;
    validTo?: string;
  } | null;
  usageRevision: number;
  sourceCardUrl: string | null;
  oneShotSource?: { step: string; hostId: string; outcome: string; template: string | null; codingProvenance?: CallProvenance } | null;
}

export interface LedgerProject {
  id: string;
  label: string;
}


export interface CallProvenance {
  stepId?: string;
  aspect?: string;
  trigger: CallTrigger;
  parentTrigger?: CallTrigger;
  coTrigger?: CallTrigger;
  verificationFindingIds?: string[];
}

interface CallTrigger {
  cause: string;
  round?: number;
  decisionId?: string;
  findingIds?: string[];
  primaryFindingId?: string;
  chargedFindingId?: string;
  sharedFindingCost?: boolean;
}

export interface CallSeriesPoint {
  offsetMs: number;
  fromMs: number;
  untilMs: number;
  totals: CallTotals;
}

export const dimensions = [
  { key: 'host', label: 'Host' }, { key: 'model', label: 'Model' }, { key: 'level', label: 'Level' },
  { key: 'step', label: 'Step' }, { key: 'cause', label: 'Cause' }, { key: 'kind', label: 'Call kind' },
  { key: 'cardClass', label: 'Card class' },
] as const;

export type Dimension = typeof dimensions[number]['key'];
export type ScopeFilters = Partial<Record<Dimension, string>>;
export type CompareMode = '' | 'period' | 'model';

export interface ScenarioSample {
  calls: number;
  knownTokens: number;
  pricedCalls: number;
  unpricedKnownTokens: number;
  missingUsage: number;
  listUsd: number | null;
}

export interface ScenarioResult {
  baseline: ScenarioSample;
  scenario: ScenarioSample;
  removedCalls: number;
  waitingMatches: number;
  roundMatches: number;
  overlap: number;
  comparableCalls: number;
  comparableDeltaUsd: number | null;
  detailFromMs: number;
  assumptions: string[];
}

export function callLabel(value: string): string {
  switch (value) {
    case 'unknown': return 'Unknown';
    case 'wait': return 'Wait';
    case 'status': return 'Status check';
    case 'work': return 'Work';
    default: return value.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/-/g, ' ');
  }
}
