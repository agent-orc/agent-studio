import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

/** Goal API shapes (AGT-4768). The backend serves exactly these; JSON is camelCase. */
type GoalType = 'outcome' | 'guardrail';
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

/** Team route id of the Goals page for one project (display name, registry id or short code). */
export function goalsRoute(project: string): string { return `goals:${project}`; }

/** The project part of a `goals:<project>` team route id, or null for any other id. */
export function goalsProjectOf(teamMemberId: string | null | undefined): string | null {
  return teamMemberId?.startsWith('goals:') ? teamMemberId.slice('goals:'.length) || null : null;
}

/** Guardrails by rank (unranked last), ties and the rest by key number. */
export function sortGuardrails(goals: readonly GoalView[]): GoalView[] {
  return goals.filter(goal => goal.type === 'guardrail')
    .sort((a, b) => (a.rank ?? Number.MAX_SAFE_INTEGER) - (b.rank ?? Number.MAX_SAFE_INTEGER) || compareGoalKeys(a.key, b.key));
}

/** Outcomes by key number. */
export function sortOutcomes(goals: readonly GoalView[]): GoalView[] {
  return goals.filter(goal => goal.type === 'outcome').sort((a, b) => compareGoalKeys(a.key, b.key));
}

/** Keep the existing rank or key order within each lifecycle state. */
export function groupGoalStates(goals: readonly GoalView[]): [GoalView['state'], GoalView[]][] {
  const groups = new Map<GoalView['state'], GoalView[]>();
  for (const goal of goals) {
    const group = groups.get(goal.state);
    if (group) group.push(goal);
    else groups.set(goal.state, [goal]);
  }
  return [...groups];
}

function compareGoalKeys(a: string, b: string): number {
  return goalNumber(a) - goalNumber(b) || a.localeCompare(b);
}

function goalNumber(key: string): number {
  const match = /-G(\d+)$/i.exec(key);
  return match ? Number(match[1]) : Number.MAX_SAFE_INTEGER;
}

const STATE_LABELS: Record<string, string> = {
  draft: 'Draft', rejected: 'Rejected', proposed: 'Proposed', active: 'Active', achieved: 'Achieved', closed: 'Closed', dropped: 'Dropped',
  defined: 'Defined', healthy: 'Healthy', 'at-risk': 'At risk', breached: 'Breached',
};
const STATE_TONES: Record<GoalType, Record<string, StatusTone>> = {
  guardrail: { defined: 'neutral', healthy: 'success', 'at-risk': 'warning', breached: 'danger' },
  outcome: { proposed: 'neutral', active: 'info', achieved: 'success', closed: 'neutral', dropped: 'neutral' },
};
const HEALTH_LABELS: Record<OutcomeHealth, string> = { 'on-track': 'On track', 'at-risk': 'At risk', 'off-track': 'Off track' };
const HEALTH_TONES: Record<OutcomeHealth, StatusTone> = { 'on-track': 'success', 'at-risk': 'warning', 'off-track': 'danger' };

export function goalStateLabel(state: string): string { return STATE_LABELS[state] ?? sentenceCase(state); }
export function goalStateTone(goal: Pick<GoalView, 'type' | 'state'>): StatusTone { return STATE_TONES[goal.type]?.[goal.state] ?? 'neutral'; }
export function healthLabel(health: OutcomeHealth): string { return HEALTH_LABELS[health] ?? sentenceCase(health); }
export function healthTone(health: OutcomeHealth): StatusTone { return HEALTH_TONES[health] ?? 'neutral'; }

/** 'security-officer' -> 'Security officer'. */
export function teamMemberLabel(id: string): string { return id.startsWith('@') || id.includes(' · ') ? id : sentenceCase(id); }

function sentenceCase(value: string): string {
  const words = value.replace(/[-_]+/g, ' ').trim();
  return words ? words.charAt(0).toUpperCase() + words.slice(1) : value;
}

/** The newest state change: the server projection, else the newest history entry without a field. */
export function lastStateChange(goal: Pick<GoalView, 'lastStateChange' | 'history'>): GoalHistoryEntry | null {
  if (goal.lastStateChange) return goal.lastStateChange;
  return [...goal.history].reverse().find(entry => !entry.field) ?? null;
}

/** 'From proposed to active' or 'Created as defined'. */
export function transitionLabel(entry: GoalHistoryEntry): string {
  return entry.from ? `${goalStateLabel(entry.from)} to ${goalStateLabel(entry.to).toLowerCase()}` : `Created as ${goalStateLabel(entry.to).toLowerCase()}`;
}
