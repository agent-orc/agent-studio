export interface InstallationRole {
  id: string;
  title: string;
  charter: string;
  state: string;
  grantState: string;
  grantExpiresUtc: string | null;
  revision: number | null;
  charterRevision: string;
  operations: string[];
  available: boolean;
  instanceId?: string | null;
  name?: string | null;
  handle?: string | null;
}

interface MeasurementRule {
  comparator: 'atMost' | 'atLeast';
  target: number | null;
  unit: string;
  cadence: 'daily' | 'weekly';
  minimumCoverage: number;
  minimumSample: number;
  version: number;
  factSource: string;
  population: string;
}

interface Measurement {
  period: { startUtc: string; endUtc: string; cutoffUtc: string; provisional: boolean };
  observedAtUtc: string;
  value: number | null;
  numerator: number | null;
  denominator: number;
  sample: number;
  missing: number;
  coverage: number | null;
  status: string;
  trend: number | null;
  evidence: string[];
}

interface InstallationGoal {
  id: string;
  title: string;
  duty: string;
  rule: MeasurementRule;
  measurement: Measurement | null;
  receiptKey: string | null;
  gaps: string[];
}

interface InstallationDuty {
  id: string;
  title: string;
  state: string;
  nextDueUtc: string | null;
  reason: string | null;
  receiptKey: string | null;
}

export interface InstallationCard {
  id: string;
  watchPath: string;
}

interface InstallationAssignment {
  id: string;
  title: string;
  cadence: string;
  state: string;
  nextDueUtc: string | null;
  capUsd: number;
  reason: string | null;
  card: InstallationCard | null;
}

interface InstallationAction {
  id: string;
  kind: string;
  actor: string;
  atUtc: string;
  result: string;
  receiptKey: string | null;
  card: InstallationCard | null;
  resultVersion: string | null;
}

export interface InstallationCost {
  id: string;
  title: string;
  ceilingTokens: number;
  ceilingUsd: number;
  spentTokens: number;
  pricedUsd: number;
  reservedTokens: number;
  reservedUsd: number;
  remainingTokens: number | null;
  remainingUsd: number | null;
  missingPrice: number;
  missingUsage: number;
}

export interface InstallationDetail {
  role: InstallationRole;
  asOfUtc: string;
  goals: InstallationGoal[];
  duties: InstallationDuty[];
  assignments: InstallationAssignment[];
  actions: InstallationAction[];
  authorityHistory: { action: string; at: string; actor: string; state: string; activationRevision: number }[];
  costs: InstallationCost[];
  total: InstallationCost;
  budgetStartUtc: string;
  model: string;
  thinking: string;
}
