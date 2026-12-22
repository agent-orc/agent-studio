/**
 * Labels of goal states and team member ids, shared by the Goals list
 * (features/team-member-team) and the goal page (features/goals, AGT-5288).
 */
const STATE_LABELS: Record<string, string> = {
  draft: 'Draft', rejected: 'Rejected', proposed: 'Proposed', active: 'Active', achieved: 'Achieved', closed: 'Closed', dropped: 'Dropped',
  defined: 'Defined', healthy: 'Healthy', 'at-risk': 'At risk', breached: 'Breached',
};

export function goalStateLabel(state: string): string { return STATE_LABELS[state] ?? sentenceCase(state); }

/** 'security-officer' -> 'Security officer'. */
export function teamMemberLabel(id: string): string { return id.startsWith('@') || id.includes(' · ') ? id : sentenceCase(id); }

export function sentenceCase(value: string): string {
  const words = value.replace(/[-_]+/g, ' ').trim();
  return words ? words.charAt(0).toUpperCase() + words.slice(1) : value;
}
