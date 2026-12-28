import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

import type { GoalHistoryEntry, GoalResponsible, GoalType, GoalView, OutcomeHealth } from '../../../models/project-goals.model';
import { goalStateLabel, isArchivedGoal, sentenceCase, teamMemberLabel } from '../../../domain/goals/goal-labels';
export { goalStateLabel, isArchivedGoal, teamMemberLabel } from '../../../domain/goals/goal-labels';
export type { GoalDocument, GoalList, GoalView } from '../../../models/project-goals.model';

export { goalsRoute } from '../../../core/navigation/studio-route';

/** Team route id of the workspace-wide Goals page, opened with All projects (AGT-5116). */
export const WORKSPACE_GOALS_ROUTE = 'goals';

/** The project part of a `goals:<project>` team route id, or null for any other id. */
export function goalsProjectOf(teamMemberId: string | null | undefined): string | null {
  return teamMemberId?.startsWith('goals:') ? teamMemberId.slice('goals:'.length) || null : null;
}

/** Goals without a responsible member stand first in their group (AGT-5559). */
function compareFilled(a: GoalView, b: GoalView): number {
  return Number(a.responsible.filled) - Number(b.responsible.filled);
}

/** Unfilled first, then Guardrails by rank (unranked last), ties and the rest by key number. */
export function sortGuardrails(goals: readonly GoalView[]): GoalView[] {
  return goals.filter(goal => goal.type === 'guardrail')
    .sort((a, b) => compareFilled(a, b) || (a.rank ?? Number.MAX_SAFE_INTEGER) - (b.rank ?? Number.MAX_SAFE_INTEGER) || compareGoalKeys(a.key, b.key));
}

/** Unfilled first, then Outcomes by key number. */
export function sortOutcomes(goals: readonly GoalView[]): GoalView[] {
  return goals.filter(goal => goal.type === 'outcome').sort((a, b) => compareFilled(a, b) || compareGoalKeys(a.key, b.key));
}

/** Guardrails, then the Outcomes that did not end. */
export function openGoals(goals: readonly GoalView[]): GoalView[] {
  return [...sortGuardrails(goals), ...sortOutcomes(goals).filter(goal => !isArchivedGoal(goal))];
}

/** Orders the archive: the newest end first, an unknown date last (AGT-5558). */
export function newestArchivedFirst(a: GoalView, b: GoalView): number {
  const time = (goal: GoalView) => Date.parse(goal.archivedAt ?? '') || 0;
  return time(b) - time(a);
}

/** The achieved, closed and dropped Outcomes, newest first. */
export function archivedGoals(goals: readonly GoalView[]): GoalView[] {
  return sortOutcomes(goals).filter(isArchivedGoal).sort(newestArchivedFirst);
}

/** Who answered for an ended goal: nobody has to act on it, so a member that left still stands with its name. */
export function archivedResponsible(goal: GoalView): GoalResponsible {
  return goal.responsible.filled ? goal.responsible : { name: goal.ownerName || teamMemberLabel(goal.owner), filled: true };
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

const STATE_TONES: Record<GoalType, Record<string, StatusTone>> = {
  guardrail: { defined: 'neutral', healthy: 'success', 'at-risk': 'warning', breached: 'danger' },
  outcome: { proposed: 'neutral', active: 'info', achieved: 'success', closed: 'neutral', dropped: 'neutral' },
};
const HEALTH_LABELS: Record<OutcomeHealth, string> = { 'on-track': 'On track', 'at-risk': 'At risk', 'off-track': 'Off track' };
const HEALTH_TONES: Record<OutcomeHealth, StatusTone> = { 'on-track': 'success', 'at-risk': 'warning', 'off-track': 'danger' };

export function goalStateTone(goal: Pick<GoalView, 'type' | 'state'>): StatusTone { return STATE_TONES[goal.type]?.[goal.state] ?? 'neutral'; }
export function healthLabel(health: OutcomeHealth): string { return HEALTH_LABELS[health] ?? sentenceCase(health); }
export function healthTone(health: OutcomeHealth): StatusTone { return HEALTH_TONES[health] ?? 'neutral'; }


/** The newest state change: the server projection, else the newest history entry without a field. */
export function lastStateChange(goal: Pick<GoalView, 'lastStateChange' | 'history'>): GoalHistoryEntry | null {
  if (goal.lastStateChange) return goal.lastStateChange;
  return [...goal.history].reverse().find(entry => !entry.field) ?? null;
}

/** 'From proposed to active' or 'Created as defined'. */
export function transitionLabel(entry: GoalHistoryEntry): string {
  return entry.from ? `${goalStateLabel(entry.from)} to ${goalStateLabel(entry.to).toLowerCase()}` : `Created as ${goalStateLabel(entry.to).toLowerCase()}`;
}
