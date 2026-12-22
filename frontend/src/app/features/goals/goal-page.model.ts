import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { GoalComputedState, GoalMilestone, GoalMilestoneDisplayState, GoalView } from '../../models/project-goals.model';
import { goalStateLabel, teamMemberLabel } from '../../domain/goals/goal-labels';

/** A state label and the tone of its indicator. */
export interface StatePresentation { label: string; tone: StatusTone }

const COMPUTED_STATES: Record<GoalComputedState, StatePresentation> = {
  running: { label: 'Running', tone: 'running' },
  'waiting-for-owner': { label: 'Waiting for owner', tone: 'warning' },
  'at-risk': { label: 'At risk', tone: 'warning' },
  stalled: { label: 'Stalled', tone: 'danger' },
  paused: { label: 'Paused', tone: 'neutral' },
};

const MILESTONE_STATES: Record<GoalMilestoneDisplayState, StatePresentation> = {
  planned: { label: 'Planned', tone: 'neutral' },
  moved: { label: 'Moved', tone: 'info' },
  overdue: { label: 'Overdue', tone: 'warning' },
  reached: { label: 'Reached', tone: 'success' },
  missed: { label: 'Missed', tone: 'danger' },
};

/** The stored lifecycle state; a proposed Outcome reads as Draft on the goal page. */
export function lifecycleLabel(state: string): string {
  return state === 'proposed' ? 'Draft' : goalStateLabel(state);
}

/** The computed state (owner decision E3); an unknown state falls back to neutral. */
export function computedStatePresentation(state: string): StatePresentation {
  return COMPUTED_STATES[state as GoalComputedState] ?? { label: goalStateLabel(state), tone: 'neutral' };
}

export function milestoneStatePresentation(state: string): StatePresentation {
  return MILESTONE_STATES[state as GoalMilestoneDisplayState] ?? { label: goalStateLabel(state), tone: 'neutral' };
}

/** Milestones in the order of their due dates, ties by id number. */
export function milestonesByDue(milestones: readonly GoalMilestone[] | undefined): GoalMilestone[] {
  return [...milestones ?? []].sort((a, b) => a.due.localeCompare(b.due) || idNumber(a.id) - idNumber(b.id));
}

/** The first milestone by due date that is neither reached nor missed. */
export function nextMilestone(milestones: readonly GoalMilestone[] | undefined): GoalMilestone | null {
  return milestonesByDue(milestones).find(milestone => milestone.state === 'planned') ?? null;
}

export function criteriaDone(milestone: GoalMilestone): number {
  return milestone.criteria.filter(criterion => criterion.done).length;
}

/** The accountable person: the human owner of the goal read (AGT-5286), else the answering team member. */
export function goalOwnerLabel(goal: GoalView): string {
  return goal.humanOwner?.trim() || answeringMember(goal);
}

/** The team lead instance, else its role, else the answering team member. */
export function goalTeamLeadLabel(goal: GoalView): string {
  const lead = goal.teamLeadInstance?.trim() || goal.teamLeadRole?.trim();
  return lead ? teamMemberLabel(lead) : answeringMember(goal);
}

/** Pause and Resume apply to an active or paused Outcome only. */
export function pauseAction(goal: GoalView): 'pause' | 'resume' | null {
  if (goal.type !== 'outcome') return null;
  return goal.state === 'active' ? 'pause' : goal.state === 'paused' ? 'resume' : null;
}

/** The earliest resume date the move route accepts: tomorrow (UTC), as yyyy-MM-dd. */
export function earliestResumeDate(now: Date): string {
  const tomorrow = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate() + 1));
  return tomorrow.toISOString().slice(0, 10);
}

function answeringMember(goal: GoalView): string {
  return goal.ownerName || teamMemberLabel(goal.owner);
}

function idNumber(id: string): number {
  return Number(/\d+/.exec(id)?.[0] ?? Number.MAX_SAFE_INTEGER);
}
