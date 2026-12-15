/** Goal API shapes (AGT-4768). The backend serves exactly these; JSON is camelCase. */
export type GoalType = 'outcome' | 'guardrail';
type OutcomeState = 'proposed' | 'active' | 'achieved' | 'closed' | 'dropped';
type GuardrailState = 'defined' | 'healthy' | 'at-risk' | 'breached';
export type OutcomeHealth = 'on-track' | 'at-risk' | 'off-track';

export interface GoalHistoryEntry {
  at: string;
  actor: string;
  reason: string;
  from: string | null;
  to: string;
  field?: string | null;
}

export interface GoalDocument { id: string; key: string | null; title: string; status: string; entryPath: string }

export interface GoalView {
  key: string;
  type: GoalType;
  title: string;
  state: OutcomeState | GuardrailState | 'draft' | 'rejected';
  owner: string;
  ownerName?: string | null;
  contributorNames?: string[];
  contributors: string[];
  measure: string | null;
  targetDate: string | null;
  health: OutcomeHealth | null;
  heldAs: string | null;
  check: { what: string; frequency: string } | null;
  threshold: { value: string; status: 'proposed' | 'confirmed' } | null;
  consequence: string | null;
  reviewDate: string | null;
  rank: number | null;
  hardLimit: boolean;
  continuesOutcome: string | null;
  history: GoalHistoryEntry[];
  lastStateChange: GoalHistoryEntry | null;
  lastReport?: { atUtc: string; state: string; trend: 'improving' | 'steady' | 'worsening' | 'unknown' } | null;
  stale?: boolean;
  documents: GoalDocument[];
  path: string;
  revision: string;
}

export interface GoalList {
  projectName: string;
  folder: string;
  count: number;
  items: GoalView[];
  invalid: { path: string; error: string }[];
}
