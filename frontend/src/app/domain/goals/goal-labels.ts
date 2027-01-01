/**
 * Labels of goal states and team member ids, shared by the Goals list
 * (features/team-member-team) and the goal page (features/goals, AGT-5288),
 * and which states are open.
 */
const STATE_LABELS: Record<string, string> = {
  draft: 'Draft', rejected: 'Rejected', proposed: 'Proposed', active: 'Active', achieved: 'Achieved', closed: 'Closed', dropped: 'Dropped',
  defined: 'Defined', healthy: 'Healthy', 'at-risk': 'At risk', breached: 'Breached',
};

/** A draft still waits for the Owner; the others are final. */
const NOT_OPEN_STATES: ReadonlySet<string> = new Set(['draft', 'rejected', 'achieved', 'closed', 'dropped']);

/** Whether the team still works toward the goal: a Guardrail always, an Outcome until it ends. */
export function isOpenGoal(goal: { readonly state: string }): boolean { return !NOT_OPEN_STATES.has(goal.state); }

const ARCHIVE_STATES: ReadonlySet<string> = new Set(['achieved', 'closed', 'dropped']);

/** Whether the goal stands in the archive (AGT-5558): an Outcome that ended; a Guardrail never. */
export function isArchivedGoal(goal: { readonly type: string; readonly state: string }): boolean {
  return goal.type === 'outcome' && ARCHIVE_STATES.has(goal.state);
}

export function goalStateLabel(state: string): string { return STATE_LABELS[state] ?? sentenceCase(state); }

/** 'security-officer' -> 'Security officer'. */
export function teamMemberLabel(id: string): string { return id.startsWith('@') || id.includes(' · ') ? id : sentenceCase(id); }

export function sentenceCase(value: string): string {
  const words = value.replace(/[-_]+/g, ' ').trim();
  return words ? words.charAt(0).toUpperCase() + words.slice(1) : value;
}
