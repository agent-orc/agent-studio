/** Goal API shapes (AGT-4768). The backend serves exactly these; JSON is camelCase. */
export type GoalType = 'outcome' | 'guardrail';
type OutcomeState = 'proposed' | 'active' | 'paused' | 'achieved' | 'closed' | 'dropped';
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

/** One criterion of a milestone (AGT-5277). */
interface GoalMilestoneCriterion { id: string; text: string; done: boolean; evidenceRef?: string | null; checkedBy?: string | null; checkedAt?: string | null }

/** A due-date move of a milestone; the reason is required by the move route. */
interface GoalMilestoneMove { at: string; actor: string; fromDue: string; toDue: string; reason: string }

/** The server's display state: the stored planned, reached or missed, with planned shown as moved or overdue. */
export type GoalMilestoneDisplayState = 'planned' | 'moved' | 'overdue' | 'reached' | 'missed';

export interface GoalMilestone {
  id: string;
  title: string;
  due: string;
  state: 'planned' | 'reached' | 'missed';
  displayState: GoalMilestoneDisplayState;
  criteria: GoalMilestoneCriterion[];
  moves: GoalMilestoneMove[];
  reachedAt?: string | null;
  reachedBy?: string | null;
}

/** Computed state of an active or paused Outcome (AGT-5282, owner decision E3). */
export type GoalComputedState = 'running' | 'waiting-for-owner' | 'at-risk' | 'stalled' | 'paused';

export interface GoalMilestoneForecast {
  milestoneId: string; title: string; due: string; openCards: number;
  forecastDate: string | null; late: boolean;
}

/** Kinds of goal problem (AGT-5283); an unknown kind still renders with its raw name. */
type GoalProblemKind = 'escalated' | 'parked' | 'red-gate' | 'quota-stop' | 'guardrail-breached' | 'milestone-overdue';

/** One problem of a goal: `ref` is a card key, a Guardrail key or a milestone id; `onIt` is null when nobody is named. */
export interface GoalProblem { kind: GoalProblemKind | string; ref: string; title: string; since: string; onIt: string | null }

/** `GET /api/projects/{p}/goals/{key}/status`; `state` is null for a goal that is not an active or paused Outcome. */
export interface GoalStatus {
  key: string;
  state: GoalComputedState | null;
  rule: string | null;
  forecast: GoalMilestoneForecast | null;
  continuesWhen: string | null;
  evaluatedAtUtc: string;
  /** Sorted by `since`; absent from servers before AGT-5283. */
  problems?: GoalProblem[];
}

/**
 * One entry of `GET /api/projects/{p}/goals/{key}/decisions` (AGT-5276), newest first.
 * `choice` of an open record is the recommended option; `decidedByKind` is the kind of
 * the last decider of the effective step (`owner`, `operator`, `team-member`, ...).
 */
export interface GoalDecision {
  id: string;
  question: string;
  status: 'open' | 'decided' | 'overridden' | string;
  choice: string | null;
  decidedByKind: string | null;
  atUtc: string;
}

/** Result of a goal write such as the move route. */
export interface GoalWriteResult { success: boolean; errorCode: string | null; error: string | null; goal: GoalView | null }

/**
 * The one member that answers for a goal (AGT-5559). Without a member `filled`
 * is false and only `role` may be named; a goal held by the Owner has no `instanceId`.
 */
export interface GoalResponsible { handle?: string | null; name?: string | null; role?: string | null; filled: boolean; instanceId?: string | null }

/** The members "Choose" offers, from `POST /api/projects/{p}/team/load`; the id lists name who is in each team. */
export interface GoalTeam {
  definition: { members: string[] };
  workspaceMembers: string[];
  members: { id: string; name: string; handle: string; role: string; state: string }[];
}

export interface GoalDocument { id: string; key: string | null; title: string; status: string; entryPath: string }

/** The goal's own document, of the kind `goal` (AGT-5554). */
interface GoalPageDocument { id: string; title: string; entryPath: string }

export interface GoalView {
  key: string;
  type: GoalType;
  title: string;
  state: OutcomeState | GuardrailState | 'draft' | 'rejected';
  owner: string;
  ownerName?: string | null;
  responsible: GoalResponsible;
  contributorNames?: string[];
  contributors: string[];
  measure: string | null;
  targetDate: string | null;
  health: OutcomeHealth | null;
  heldAs: string | null;
  /** Outcome team (AGT-5286); absent on older goals. */
  humanOwner?: string | null;
  team?: 'workspace' | 'project' | null;
  teamLeadRole?: string | null;
  teamLeadInstance?: string | null;
  /** Team-lead mode (AGT-5291); a missing mode means shadow. */
  mode?: GoalMode | null;
  pausedUntil?: string | null;
  /** Time of the move to achieved, closed or dropped (AGT-5558); null for a goal outside the archive. */
  archivedAt?: string | null;
  computedState?: GoalComputedState | null;
  /** Number of the goal's problems (AGT-5283); only the goal list carries it. */
  problemCount?: number;
  milestones?: GoalMilestone[];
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
  /** Null without one; absent from servers before AGT-5554. */
  page?: GoalPageDocument | null;
  path: string;
  revision: string;
}

/** Team-lead mode of an Outcome (AGT-5291, GS-20): shadow proposes, active acts. */
type GoalMode = 'shadow' | 'active';

/** Journal entry kinds (AGT-5284). */
type GoalJournalKind = 'state' | 'milestone' | 'governance' | 'decision' | 'team-lead-report' | 'operator';

/** One entry of `GET /api/projects/{p}/goals/{key}/journal`, newest first. */
export interface GoalJournalEntry {
  id: string;
  at: string;
  author: string;
  authorKind: string;
  kind: GoalJournalKind | string;
  text: string;
  refs: string[];
}

/** A journal page; `nextBefore` reads the next older page and is null on the last one. */
export interface GoalJournalPage { entries: GoalJournalEntry[]; nextBefore: string | null }

/**
 * The goal cost account of AGT-5014 T5,
 * `GET /api/workspaces/{w}/projects/{p}/quota/goals/{goalKey}`: priced spend
 * of the goal's cards, entries without a price counted apart, and the
 * read health of the token ledger.
 */
export interface GoalCostAccount {
  goalKey: string;
  cards?: { cardKey: string; pricedUsd: number }[];
  totalPricedUsd: number;
  unpricedEntryCount: number;
  freshness?: { status: 'complete' | 'partial' | 'unavailable' | string; asOf?: string | null; warning?: string | null } | null;
}

export interface GoalList {
  projectName: string;
  folder: string;
  count: number;
  items: GoalView[];
  invalid: { path: string; error: string }[];
}
