import { sentenceCase } from '../../domain/goals/goal-labels';
import { laneName } from '../../models/lane-presentation';
import type { GoalDecision, GoalProblem } from '../../models/project-goals.model';
import { TaskState } from '../../models/task.model';
import type { StatePresentation } from './goal-page.model';

/**
 * The recommended option of every owner escalation of a hard-limit conflict.
 * `TeamMemberGoals.PrepareDecisions` (AGT-4768, owner decision E12) turns such a
 * conflict into a decision request with the options "Hold the hard limit" and
 * "Owner decides how to proceed" and recommends the first; an open record's
 * choice is its recommendation.
 */
const HARD_LIMIT_RECOMMENDATION = 'Hold the hard limit';
export const HARD_LIMIT_ALTERNATIVE = 'Owner decides how to proceed';

/** How many decided or overridden records U4 lists after the open ones. */
export const RECENT_DECISIONS = 5;

const CARD_PROBLEMS = new Set(['escalated', 'parked', 'red-gate', 'quota-stop']);

const PROBLEMS: Record<string, StatePresentation> = {
  // A card in the escalated lane reads with the lane's own name (DR-6).
  escalated: { label: laneName(TaskState.Escalated), tone: 'danger' },
  parked: { label: 'Parked', tone: 'warning' },
  'red-gate': { label: 'Red gate', tone: 'danger' },
  'quota-stop': { label: 'Quota stop', tone: 'warning' },
  'guardrail-breached': { label: 'Guardrail breached', tone: 'danger' },
  'milestone-overdue': { label: 'Milestone overdue', tone: 'warning' },
};

const DECISION_STATES: Record<string, StatePresentation> = {
  open: { label: 'Open', tone: 'info' },
  decided: { label: 'Decided', tone: 'success' },
  overridden: { label: 'Overridden', tone: 'warning' },
};

const DECIDERS: Record<string, string> = { owner: 'Owner', operator: 'Operator', 'team-member': 'Team member' };

/** An open owner escalation of a hard-limit conflict. */
export function isHardLimitEscalation(decision: GoalDecision): boolean {
  return decision.status === 'open' && decision.choice === HARD_LIMIT_RECOMMENDATION;
}

export function hardLimitEscalations(decisions: readonly GoalDecision[]): GoalDecision[] {
  return decisions.filter(isHardLimitEscalation);
}

/**
 * U4 decisions below the escalations: the other open records, then the most
 * recent decided or overridden ones, each in the server's newest-first order.
 */
export function otherDecisions(decisions: readonly GoalDecision[]): { open: GoalDecision[]; recent: GoalDecision[] } {
  const open = decisions.filter(decision => decision.status === 'open' && !isHardLimitEscalation(decision));
  const recent = decisions.filter(decision => decision.status !== 'open').slice(0, RECENT_DECISIONS);
  return { open, recent };
}

export function problemPresentation(kind: string): StatePresentation {
  return PROBLEMS[kind] ?? { label: sentenceCase(kind), tone: 'warning' };
}

/** A card problem links to its card; a breached Guardrail to its goal page; a milestone stays on this page. */
export function problemTarget(problem: GoalProblem): 'card' | 'goal' | null {
  if (CARD_PROBLEMS.has(problem.kind)) return 'card';
  return problem.kind === 'guardrail-breached' ? 'goal' : null;
}

export function decisionStatePresentation(status: string): StatePresentation {
  return DECISION_STATES[status] ?? { label: sentenceCase(status), tone: 'neutral' };
}

export function deciderLabel(kind: string | null): string {
  return kind ? DECIDERS[kind] ?? sentenceCase(kind) : 'Unknown';
}
