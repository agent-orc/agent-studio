import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type {
  GoalComputedState, GoalCostAccount, GoalJournalEntry, GoalMilestone, GoalMilestoneDisplayState, GoalTeam, GoalView,
} from '../../models/project-goals.model';
import type { RegistryProjectSummary } from '../../models/task.model';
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

/** The registry project a goal address names: by id, display name or short code. */
export function resolveProject(projects: readonly RegistryProjectSummary[], address: string): RegistryProjectSummary | null {
  const wanted = address.trim().toLowerCase();
  return projects.find(project => project.id.toLowerCase() === wanted)
    ?? projects.find(project => project.displayName.toLowerCase() === wanted)
    ?? projects.find(project => project.shortCode?.toLowerCase() === wanted)
    ?? null;
}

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

/** What the Owner can do with an Outcome: start it, pause it, resume it, or bring it back from the archive (AGT-5558). */
export type OwnerMove = 'start' | 'pause' | 'resume' | 'bring-back';

/** The next move of the Owner; a dropped Outcome is final. */
export function ownerMove(goal: GoalView): OwnerMove | null {
  if (goal.type !== 'outcome') return null;
  switch (goal.state) {
    case 'proposed': return 'start';
    case 'active': return 'pause';
    case 'paused': return 'resume';
    case 'achieved':
    case 'closed': return 'bring-back';
    default: return null;
  }
}

/** Why the goal is in the archive, as one sentence: Studio's own move or the reason somebody gave. */
export function archiveReason(goal: GoalView): string {
  const change = goal.lastStateChange;
  if (!change) return '';
  if (change.actor === 'Studio' && change.reason === 'All milestones reached') return 'All milestones are reached.';
  return /[.!?]$/.test(change.reason) ? change.reason : `${change.reason}.`;
}

/** The earliest resume date the move route accepts: tomorrow (UTC), as yyyy-MM-dd. */
export function earliestResumeDate(now: Date): string {
  const tomorrow = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate() + 1));
  return tomorrow.toISOString().slice(0, 10);
}

function idNumber(id: string): number {
  return Number(/\d+/.exec(id)?.[0] ?? Number.MAX_SAFE_INTEGER);
}

/** The U5 kind filter (DR-11): All or one journal kind. */
export type JournalFilter = 'all' | 'team-lead-report' | 'decision' | 'milestone';

export const JOURNAL_FILTERS: readonly { value: JournalFilter; label: string; testid: string }[] = [
  { value: 'all', label: 'All', testid: 'goal-journal-filter-all' },
  { value: 'team-lead-report', label: 'Reports', testid: 'goal-journal-filter-reports' },
  { value: 'decision', label: 'Decisions', testid: 'goal-journal-filter-decisions' },
  { value: 'milestone', label: 'Milestones', testid: 'goal-journal-filter-milestones' },
];

const JOURNAL_KINDS: Record<string, string> = {
  state: 'State', milestone: 'Milestone', governance: 'Governance', decision: 'Decision',
  'team-lead-report': 'Report', operator: 'Operator note',
};

export function journalKindLabel(kind: string): string {
  return JOURNAL_KINDS[kind] ?? goalStateLabel(kind);
}

export function filterJournal(entries: readonly GoalJournalEntry[], filter: JournalFilter): GoalJournalEntry[] {
  return filter === 'all' ? [...entries] : entries.filter(entry => entry.kind === filter);
}

/** Appends an older page, dropping entries already shown (a retried page must not duplicate rows). */
export function appendJournal(shown: readonly GoalJournalEntry[], older: readonly GoalJournalEntry[]): GoalJournalEntry[] {
  const ids = new Set(shown.map(entry => entry.id));
  return [...shown, ...older.filter(entry => !ids.has(entry.id))];
}

/** A team member id reads as its label; a person or Studio keeps its name. */
export function journalAuthorLabel(entry: GoalJournalEntry): string {
  return entry.authorKind === 'team-member' ? teamMemberLabel(entry.author) : entry.author;
}

/** U6 (AGT-5290): who carries the goal and how its team lead runs. */
export interface GoalTeamPresentation {
  humanOwner: string;
  team: string;
  teamLeadRole: string | null;
  /** Null when no team-lead instance runs; mode and cadence then read "not running". */
  teamLeadInstance: string | null;
  mode: 'Shadow' | 'Active' | null;
  cadence: string | null;
}

/** The fixed team-lead cadence until AGT-5291 exposes the next run time. */
const TEAM_LEAD_CADENCE = 'daily 08:00 and on goal events';

export function goalTeamPresentation(goal: GoalView): GoalTeamPresentation {
  const instance = goal.teamLeadInstance?.trim() || null;
  const role = goal.teamLeadRole?.trim() || null;
  return {
    humanOwner: goal.humanOwner?.trim() || 'No human owner set',
    team: goal.team === 'workspace' ? 'Workspace team' : goal.team === 'project' ? 'Project team' : 'No team set',
    teamLeadRole: role ? teamMemberLabel(role) : null,
    teamLeadInstance: instance,
    mode: instance ? (goal.mode === 'active' ? 'Active' : 'Shadow') : null,
    cadence: instance ? TEAM_LEAD_CADENCE : null,
  };
}

/** U7 (AGT-5290): the figures of the goal cost account; budget and share wait for AGT-5014 T6. */
export interface GoalCostPresentation {
  spentUsd: number;
  /** Entries without a price; the spent figure is then a lower bound. */
  unpriced: number;
  /** A warning when the token ledger was not read completely, else null. */
  ledgerWarning: string | null;
}

/** Null when the answer carries no priced total, so the page never shows a made-up zero. */
export function goalCostPresentation(account: GoalCostAccount | null): GoalCostPresentation | null {
  const spent = typeof account?.totalPricedUsd === 'number' ? account.totalPricedUsd : Number.NaN;
  if (!account || !Number.isFinite(spent)) return null;
  const unpriced = Number(account.unpricedEntryCount);
  const status = account.freshness?.status ?? 'complete';
  return {
    spentUsd: spent,
    unpriced: Number.isFinite(unpriced) && unpriced > 0 ? Math.floor(unpriced) : 0,
    ledgerWarning: status === 'complete' ? null
      : account.freshness?.warning?.trim() || (status === 'unavailable' ? 'The token ledger could not be read.' : 'The token ledger was read only in part.'),
  };
}

/** One entry of "Choose"; a contributor of the goal cannot answer for it as well. */
interface MemberOption { id: string; handle: string; label: string; contributes: boolean }

/** The present members of the project team, then those of the workspace team; an empty team has no group. */
export function memberGroups(team: GoalTeam, contributors: readonly string[]): { label: string; members: MemberOption[] }[] {
  const options = (ids: readonly string[]) => team.members
    .filter(member => ids.includes(member.id) && member.state !== 'inactive' && member.state !== 'retired')
    .sort((a, b) => a.name.localeCompare(b.name))
    .map(member => {
      const contributes = contributors.includes(member.handle);
      const name = member.name.toLowerCase().includes(member.role.toLowerCase()) ? member.name : `${member.name}, ${member.role}`;
      return { id: member.id, handle: member.handle, contributes, label: contributes ? `${name} (contributes already)` : name };
    });
  return [
    { label: 'Project team', members: options(team.definition.members) },
    { label: 'Workspace team', members: options(team.workspaceMembers) },
  ].filter(group => group.members.length > 0);
}
