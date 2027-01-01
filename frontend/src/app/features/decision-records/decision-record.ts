import type { VersionHistory as History, VersionHistoryEntry as HistoryEntry } from '../../models/version-history';
export { versionHistoryUrl } from '../../models/version-history';
import type { ChangePreview } from '../change-impact/change-impact.model';

type Influence = 'read' | 'cited' | 'decisive';

interface DecisionSource {
  kind: string;
  ref: string;
  revision: string;
  tokenCount?: number | null;
  project?: string | null;
  key?: string | null;
}

interface DecisionDecider {
  kind: 'owner' | 'team-member' | 'engine' | 'operator' | 'policy';
  identity: string;
  verdict: string;
  atUtc: string;
  shadow: boolean;
  model?: string | null;
  thinkingLevel?: string | null;
  readSources?: DecisionSource[] | null;
  citations?: { ref: string; weight: Exclude<Influence, 'read'>; quote: string; missingFromReadList: boolean }[] | null;
}

interface DecisionStep {
  atUtc: string;
  kind?: string;
  status?: DecisionRecord['status'];
  choice?: string | null;
  reasons?: string | null;
  deciders?: DecisionDecider[];
  teamChange?: TeamChange;
  teamHireApproval?: TeamHireApproval;
  /** AGT-4977: the consequences shown before a watched change was saved. */
  consequencesShown?: ChangePreview | null;
  /** AGT-4976: the changed object and its versions on a change step. */
  change?: DecisionChange | null;
  sensitivity?: string | null;
  /** AGT-4982: one step of a team decision flow. */
  teamDecision?: TeamDecisionStep | null;
  designGrounds?: {
    shadow: boolean;
    decisionKind: string;
    rules: { id: string; statement: string }[];
    verdict?: string | null;
    diff?: string | null;
  } | null;
  /** AGT-4980: the Organisation department's expected effect of a change. */
  expectedEffect?: ExpectedEffect | null;
  /** AGT-4980: the Organisation department's verdict after the change's window closed. */
  verdict?: ChangeVerdict | null;
  /** AGT-4980: the change a revert proposal would undo, its addressee and action. */
  revertProposal?: RevertProposal | null;
  /** A typed proposal of a member in a chat; `args` of `member.presentation.set` hold the old and new values. */
  chatProposal?: { kind: string; args: unknown } | null;
}

type ExpectedDirection = 'better' | 'worse' | 'unchanged';

export interface ExpectedEffect {
  team: string;
  author: string;
  figures: { figure: string; label: string; direction: ExpectedDirection; reason: string }[];
  reason: string;
  writtenAtUtc: string;
  writtenAfterChange: boolean;
}

export type ChangeRecommendation = 'keep' | 'watch-longer' | 'revert';

export interface ChangeVerdict {
  team: string;
  author: string;
  outcome: string;
  comparison: { figure: string; label: string; expected: ExpectedDirection; movement: string; result: 'met' | 'missed' | 'unknown' }[];
  alsoChanged: { kind: string; atUtc: string; label: string; decisionId: string | null; sameArea: boolean }[];
  recommendation: ChangeRecommendation;
  reason: string;
  writtenAtUtc: string;
  revertProposalId?: string | null;
}

export interface RevertProposal {
  changeDecisionId: string;
  objectKind: string;
  objectId: string;
  restoreVersion: string | null;
  action: 'undo-team-change' | 'restore-version';
  addresseeKind: 'owner' | 'team-member';
  addressee: string;
  team: string;
  outcome: string;
  figures: { figure: string; label: string; unit: string; before: number | null; after: number | null; movement: string }[];
}

export const RECOMMENDATION_LABELS: Record<ChangeRecommendation, string> = {
  keep: 'Keep', 'watch-longer': 'Watch longer', revert: 'Revert',
};

interface TeamDecisionStep {
  flow: string;
  role: string;
  decisionKind: string;
  right: string;
  teamVersion: string | null;
  shadow: boolean;
  comparison?: 'agree' | 'split' | null;
  unavailableRole?: string | null;
  memberId?: string | null;
}

interface TeamFlowRow {
  key: string;
  label: string;
  member: string | null;
  choice: string | null;
  detail: string | null;
  tone: 'neutral' | 'success' | 'warning' | 'info';
  status: string | null;
}

export interface TeamFlow {
  decisionKind: string;
  right: string;
  /** Sentence case, such as "With second opinion". */
  rightLabel: string;
  teamVersion: string | null;
  shadow: boolean;
  rows: TeamFlowRow[];
}

const teamRoleLabels: Record<string, string> = {
  first: 'First verdict',
  'second-opinion': 'Second opinion',
  'no-second-opinion': 'Second opinion',
  comparison: 'Comparison',
  dispute: 'Dispute decision',
  proposal: 'Proposal',
  upward: 'Decision above',
  outcome: 'Team outcome',
  'stale-revision': 'Target changed',
};

/** AGT-4982: the latest team decision flow of a record, one row per recorded step. */
export function teamFlow(record: DecisionRecord): TeamFlow | null {
  const steps = record.timeline.filter(step => step.teamDecision);
  const last = steps.at(-1)?.teamDecision;
  if (!last) return null;
  const flow = steps.filter(step => step.teamDecision?.flow === last.flow);
  const start = flow.find(step => step.teamDecision?.role === 'start')?.teamDecision ?? last;
  const rows = flow.filter(step => step.teamDecision?.role !== 'start').map((step, index): TeamFlowRow => {
    const team = step.teamDecision!;
    const role = team.role.split(':')[0];
    const unavailable = role === 'unavailable';
    const label = unavailable ? teamRoleLabels[team.unavailableRole ?? ''] ?? 'Check' : teamRoleLabels[role] ?? role;
    const member = step.deciders?.[0]?.identity ?? team.memberId ?? null;
    if (role === 'comparison') {
      return { key: `${index}:${team.role}`, label, member: null, choice: null, detail: step.reasons ?? null,
        tone: team.comparison === 'agree' ? 'success' : 'warning', status: team.comparison === 'agree' ? 'Agree' : 'Split' };
    }
    return {
      key: `${index}:${team.role}`, label, member,
      choice: step.choice ? decisionChoice(record, step.choice) : null,
      detail: step.reasons ?? null,
      tone: unavailable ? 'warning' : role === 'outcome' && !step.choice ? 'info' : 'neutral',
      status: unavailable ? 'Unavailable' : role === 'no-second-opinion' ? 'None in the team'
        : role === 'outcome' && !step.choice ? 'Open for the owner'
        : step.sensitivity ? (step.sensitivity === 'sensitive' ? 'Sensitive' : 'Not sensitive') : null,
    };
  });
  const words = start.right.replaceAll('-', ' ');
  return { decisionKind: start.decisionKind, right: start.right, rightLabel: words.charAt(0).toUpperCase() + words.slice(1),
    teamVersion: start.teamVersion, shadow: start.shadow, rows };
}

interface TeamChange {
  action: 'hire' | 'retire' | 'edit';
  before: unknown;
  after: unknown;
  weeklyCostChangeUsd: number;
}

interface TeamHireApproval {
  candidate: string;
  estimatedWeeklyUsd: number;
  currentWeeklyUsd: number;
  weeklyBudgetUsd: number | null;
}

export interface TeamDecisionEntry {
  id: string;
  question: string;
  kind: 'team-change' | 'team-hire-approval' | 'revert-proposal' | 'team-chat-proposal' | 'design-review-grounds';
  pinned: boolean;
  /** AGT-4980: status and addressee of a revert proposal. */
  status?: DecisionRecord['status'];
  addresseeKind?: 'owner' | 'team-member';
}

export interface DecisionRecord {
  id: string;
  project?: string | null;
  question: string;
  status: 'open' | 'decided' | 'overridden';
  options: { id: string; label: string; description?: string | null }[];
  choice: string | null;
  reasons: string | null;
  sensitivity?: string | null;
  deciders: DecisionDecider[];
  timeline: DecisionStep[];
  versions?: { kind: string; id: string; version: string }[];
  places?: {
    cardKeys?: string[];
    teamMemberIds?: string[];
    magazineSlugs?: string[];
    dossierPaths?: string[];
    documentPaths?: string[];
    dossierEntries: { path: string; entryId: string; kind: 'decision' | 'gate' }[];
  };
}

export function decisionChoice(record: DecisionRecord, choice = record.choice): string {
  return record.options.find(option => option.id === choice)?.label ?? choice ?? 'Awaiting a choice';
}

export function decisionRecordUrl(id: string): string {
  return '/api/decision-records/' + encodeURIComponent(id);
}

export interface DecisionContext {
  canOverride: boolean;
  workspace: string | null;
  articles: { scope: string; slug: string; title: string }[];
}

interface Usage {
  calls: number;
  tokens: number;
  listUsd: number | null;
  missingUsage: number;
  unpricedTokens: number;
}

export interface DecisionCost {
  decisionId: string;
  ledgerAvailable: boolean;
  making: { total: Usage; byDecider: { key: string; label?: string | null; totals: Usage }[] };
  waiting: { affectedCards: number; totalMilliseconds: number; cards: {
    card: string; link: string; milliseconds: number; held: boolean;
  }[] };
  consequences: { total: Usage; items: { kind: string; id: string; link: string; usage: Usage }[] };
  aftermath?: { card: string; link: string; reviewOutcome: string | null; reviewedAt: string | null; linkedBugs: string[] }[];
}

interface SourceRow {
  id: string;
  source: DecisionSource;
  readers: { identity: string; kind: DecisionDecider['kind']; influence: Influence }[];
}

const strength: Record<Influence, number> = { read: 0, cited: 1, decisive: 2 };

export function sourceRows(deciders: DecisionDecider[]): SourceRow[] {
  const rows = new Map<string, SourceRow>();
  for (const decider of deciders) {
    for (const source of decider.readSources ?? []) {
      const id = JSON.stringify([source.kind, source.ref, source.revision, source.project, source.key]);
      const row = rows.get(id) ?? { id, source, readers: [] };
      const influence = (decider.citations ?? []).reduce<Influence>((weight, citation) =>
        citation.ref === source.ref && !citation.missingFromReadList && strength[citation.weight] > strength[weight]
          ? citation.weight : weight, 'read');
      const reader = row.readers.find(person => person.identity === decider.identity && person.kind === decider.kind);
      if (!reader) row.readers.push({ identity: decider.identity, kind: decider.kind, influence });
      else if (strength[influence] > strength[reader.influence]) reader.influence = influence;
      rows.set(id, row);
    }
  }
  return [...rows.values()];
}

/** AGT-4975: one version of an object with its sequential number and date when known. */
export interface DecisionVersionPoint {
  version: string;
  number: number | null;
  atUtc: string | null;
}

/** A version set entry with the version then and the current version today. */
export interface DecisionVersionComparison {
  kind: string;
  id: string;
  then: DecisionVersionPoint;
  today: DecisionVersionPoint | null;
  changed: boolean;
  between: number | null;
  retained: boolean;
}

export interface DecisionVersionContent {
  kind: string;
  id: string;
  version: string;
  retained: boolean;
  content: string | null;
  number: number | null;
  atUtc: string | null;
  reason?: string | null;
}

const versionKindLabels: Record<string, string> = {
  'team': 'Team', 'team-member': 'Team member', 'owner-preference': 'Owner preferences', 'rule': 'Rule',
  'agent-role': 'Agent role', 'goal': 'Goal', 'prompt': 'Prompt', 'skill': 'Skill', 'agent-doc': 'Agent doc',
  'charter': 'Charter', 'document': 'Document', 'model': 'Model', 'platform': 'Platform',
};

export function versionKindLabel(kind: string): string {
  return versionKindLabels[kind] ?? kind;
}

/** The version API path; an id may hold slashes, so each of its segments is encoded on its own. */
export function versionContentUrl(entry: Pick<DecisionVersionComparison, 'kind' | 'id'>, version: string): string {
  return `/api/versions/${encodeURIComponent(entry.kind)}/${entry.id.split('/').map(encodeURIComponent).join('/')}/`
    + encodeURIComponent(version);
}

/** "v7 · 10.12." from the version history; a raw commit or digest is shortened, its full value goes to the tooltip. */
export function versionLabel(point: DecisionVersionPoint): string {
  if (point.number !== null) {
    if (!point.atUtc) return `v${point.number}`;
    const at = new Date(point.atUtc);
    const day = String(at.getUTCDate()).padStart(2, '0');
    const month = String(at.getUTCMonth() + 1).padStart(2, '0');
    return `v${point.number} · ${day}.${month}.`;
  }
  if (/^[0-9a-f]{40,64}$/.test(point.version)) return point.version.slice(0, 12);
  if (/^sha256:[0-9a-f]{64}$/.test(point.version)) return point.version.slice(0, 19);
  return point.version;
}

/** AGT-4976: the changed object of a `change` or `team-change` record. */
export interface DecisionChange {
  objectKind: string;
  objectId: string;
  beforeVersion: string | null;
  afterVersion: string | null;
  actorKind: string;
  actor: string;
  diff: { fields: string[]; linesAdded?: number | null; linesRemoved?: number | null };
  commitAuthor?: string | null;
}

/** One change record as a version history and the decision log "Changes" filter list it. */
export interface DecisionChangeEntry {
  decisionId: string;
  kind: 'change' | 'team-change';
  question: string;
  atUtc: string;
  actorKind: string;
  actor: string;
  reason: string | null;
  change: DecisionChange | null;
  projectId: string | null;
  weeklyCostChangeUsd?: number | null;
  /** AGT-4978: the measured effect; absent until the first measurement. */
  effect?: ChangeEffectSummary | null;
}

type ChangeEffectOutcome = 'better' | 'worse' | 'no-visible-effect' | 'not-attributable';
type ChangeEffectState = 'measuring' | 'still-measuring' | 'closed';

/** AGT-4978: the outcome of a change as version histories, the decision log and the magazine list it. */
export interface ChangeEffectSummary {
  state: ChangeEffectState;
  outcome: ChangeEffectOutcome | null;
  afterEndUtc: string;
  afterRuns: number;
}

export interface ChangeEffectFigure {
  figure: string;
  label: string;
  unit: string;
  lowerIsBetter: boolean;
  before: number | null;
  beforeBasis: number;
  after: number | null;
  afterBasis: number;
  beforeWeeks: (number | null)[];
  variation: number | null;
  movement: 'better' | 'worse' | 'within-variation' | 'unknown';
}

/** AGT-4978: figures before and after a watched change, its windows, what overlapped and the outcome. */
export interface ChangeEffect {
  decisionId: string;
  changedAtUtc: string;
  area: { level: 'team' | 'member' | 'instruction'; objectKind: string; objectId: string; teamIds: string[]; teamMemberIds: string[] };
  before: { startUtc: string; endUtc: string; runs: number };
  after: { startUtc: string; endUtc: string; runs: number };
  state: ChangeEffectState;
  outcome: ChangeEffectOutcome | null;
  reason: string;
  figures: ChangeEffectFigure[];
  overlaps: { kind: 'change' | 'platform' | 'model'; atUtc: string; label: string; decisionId: string | null; sameArea: boolean }[];
  computedAtUtc: string;
}

const effectOutcomeLabels: Record<ChangeEffectOutcome, string> = {
  'better': 'Better', 'worse': 'Worse', 'no-visible-effect': 'No visible effect', 'not-attributable': 'Not attributable',
};

/** The outcome, or the window state while it is still open. */
export function changeEffectLabel(effect: Pick<ChangeEffectSummary, 'state' | 'outcome'>): string {
  if (effect.outcome) return effectOutcomeLabels[effect.outcome];
  return effect.state === 'still-measuring' ? 'Still measuring' : 'Measuring';
}

export function changeEffectTone(effect: Pick<ChangeEffectSummary, 'state' | 'outcome'>):
  'success' | 'danger' | 'neutral' | 'warning' | 'info' {
  switch (effect.outcome) {
    case 'better': return 'success';
    case 'worse': return 'danger';
    case 'not-attributable': return 'warning';
    case 'no-visible-effect': return 'neutral';
    default: return effect.state === 'still-measuring' ? 'warning' : 'info';
  }
}

/** AGT-4979: one sampled run a comparison would replay, with the estimate of its three calls. */
export interface ComparisonCandidate {
  run: string;
  kind: 'team-member' | 'engine' | 'coding';
  replayable?: boolean;
  atUtc: string;
  cli: string | null;
  model: string;
  thinkingLevel: string | null;
  estimatedUsd: number;
  priced: boolean;
}

/** AGT-4979: what a comparison run would replay and cost, or why none is possible. */
export interface ComparisonPlan {
  decisionId: string;
  objectKind: string;
  objectId: string;
  beforeVersion: string | null;
  afterVersion: string | null;
  available: boolean;
  reason: string | null;
  limit: number;
  maxLimit: number;
  cases: ComparisonCandidate[];
  estimatedUsd: number;
  priced: boolean;
}

type ComparisonVerdict = 'better' | 'worse' | 'same';

export interface ComparisonSide { score: number | null; verdict: ComparisonVerdict | null; note: string | null; costUsd: number }

interface SkillCriterion {
  criterion: 'correctness' | 'permissionSafety' | 'completeness' | 'style';
  cases: number;
  wins: number;
  losses: number;
  ties: number;
  failed: number;
  missing: number;
  winShare: number | null;
  lower95: number | null;
  upper95: number | null;
  beforeVersion: string;
  afterVersion: string;
  judgeModels: string[];
}

interface ComparisonCase {
  criteria?: Record<SkillCriterion['criterion'], ComparisonVerdict> | null;
  run: string;
  kind: ComparisonCandidate['kind'];
  atUtc: string;
  model: string;
  thinkingLevel: string | null;
  scoring: 'judge';
  old: ComparisonSide;
  new: ComparisonSide;
  costUsd: number;
  error?: string | null;
}

/** AGT-4979: a comparison run of the old and the new version, kept on the change record. */
export interface ChangeComparison {
  decisionId: string;
  objectKind: string;
  objectId: string;
  beforeVersion: string;
  afterVersion: string;
  state: 'running' | 'completed' | 'failed' | 'interrupted';
  summary: 'new-better' | 'new-worse' | 'same' | null;
  limit: number;
  startedBy: string;
  startedAtUtc: string;
  finishedAtUtc: string | null;
  estimatedUsd: number;
  actualUsd: number;
  cases: ComparisonCase[];
  report?: { matched: number; insufficient: boolean; passes: boolean; criteria: SkillCriterion[] } | null;
}

export interface ChangeComparisonView { plan: ComparisonPlan; result: ChangeComparison | null }

export type VersionHistoryEntry = HistoryEntry<DecisionChangeEntry>;
export type VersionHistory = History<DecisionChangeEntry>;

const changeActorLabels: Record<string, string> = {
  'owner': 'Owner', 'team-member': 'Team member', 'operator': 'Operator', 'engine': 'Studio engine',
  'outside-studio': 'Outside the Studio',
};

/** "Outside the Studio · commit by Ada" or the actor kind with its identity. */
export function changeActorLabel(entry: DecisionChangeEntry): string {
  const kind = changeActorLabels[entry.actorKind] ?? entry.actorKind;
  if (entry.actorKind === 'outside-studio') {
    return entry.change?.commitAuthor ? `${kind} · commit by ${entry.change.commitAuthor}` : kind;
  }
  if (entry.actorKind === 'team-member') return `${kind} · ${entry.actor.replace(/^team-member:/, '')}`;
  return kind;
}

/** "Changed attributes.modelCategory" or "+3 −1 lines"; empty when the record has no diff. */
export function changeDiffLabel(change: DecisionChange | null): string {
  if (!change) return '';
  if (change.diff.fields.length > 0) {
    const shown = change.diff.fields.slice(0, 4).join(', ');
    const more = change.diff.fields.length > 4 ? ` and ${change.diff.fields.length - 4} more` : '';
    return `Changed ${shown}${more}`;
  }
  const added = change.diff.linesAdded ?? 0;
  const removed = change.diff.linesRemoved ?? 0;
  return added || removed ? `+${added} −${removed} lines` : '';
}
