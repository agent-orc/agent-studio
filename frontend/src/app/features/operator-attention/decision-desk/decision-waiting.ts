import { laneName } from '../../../models/lane-presentation';
import { TaskState, type GroupedJobs, type TaskInfo } from '../../../models/task.model';
import { attentionCard } from '../models/operator-attention.model';
import type { DecisionQueueRow } from './decision-queue';

const CAUSES = [
  'Owner decision', 'Missing input', 'Integration', 'Review infrastructure',
  'Host environment', 'Agent blocker', 'Other escalations',
] as const;

type WaitingCause = typeof CAUSES[number];
export type RoundAction = 'continue' | 'requeue' | 'integration' | 'rebase' | 'gate' | 'review';

export interface WaitingRow {
  id: string;
  key: string | null;
  project: string | null;
  title: string;
  /** The stored reason; its category prefix selects the group. */
  reason: string;
  plainReason: string;
  since: string;
  task?: TaskInfo;
  decision?: DecisionQueueRow;
  action?: RoundAction;
}

export type DecisionPanelKey = 'release' | 'escalated' | 'human-review' | 'other';

interface WaitingPanel {
  key: DecisionPanelKey;
  title: string;
  count: number;
  groups: WaitingGroup[];
}

interface WaitingGroup {
  title: string;
  rows: WaitingRow[];
  /** AGT-5490: the rows can be selected and accepted together. */
  owner?: boolean;
}

const OWNER_GROUP_TITLE = 'Finished, only you can accept';

const BLOCKER_CAUSE: Readonly<Record<string, WaitingCause>> = {
  'operator-decision': 'Owner decision',
  'human-decision-needed': 'Owner decision',
  'steer-unanswered': 'Owner decision',
  'agent-needs-input': 'Missing input',
  'needs-human-input': 'Missing input',
  'needs-input-escalate': 'Missing input',
  'integration-recovery-exhausted': 'Integration',
  'post-merge-attribution': 'Integration',
  'acceptance-integration-failed': 'Integration',
  'integration-push-blocked': 'Integration',
  'machine-blocker-quarantine': 'Integration',
  'unverified-delivery': 'Integration',
  'review-source-unavailable': 'Review infrastructure',
  'review-baseline-unavailable': 'Review infrastructure',
  'review-infrastructure-exhausted': 'Review infrastructure',
  'review-subject-unmaterialisierbar': 'Review infrastructure',
  'auto-review-stranded': 'Review infrastructure',
  'gate-infrastructure': 'Review infrastructure',
  'remote-claim-environment': 'Host environment',
  'remote-environment-preparation': 'Host environment',
  'remote-repository-unavailable': 'Host environment',
  'runner-environment-broken': 'Host environment',
  'worktree-blocked': 'Host environment',
  'environment-blocker': 'Host environment',
  environmental: 'Host environment',
  'infra-crash': 'Host environment',
  'permission-blocked': 'Host environment',
  'cli-launch-failed': 'Host environment',
  'auth-refresh-failed': 'Host environment',
  'agent-blocked': 'Agent blocker',
  'external-completion-blocked': 'Agent blocker',
  'no-completion-signal': 'Agent blocker',
  'completion-gate-unresolved': 'Agent blocker',
  'orchestrator-inconclusive': 'Agent blocker',
  'inconclusive-with-results': 'Agent blocker',
  'card-definition-invalid': 'Agent blocker',
  quarantined: 'Agent blocker',
};

function causeOf(row: WaitingRow): WaitingCause {
  const park = row.task?.parkedBlocker;
  // Older attention records can still carry the recorded [category] prefix.
  const category = park?.blockerType || /^\[([^\]]+)\]/.exec(row.reason)?.[1];
  for (const code of [park?.causeDetail, park?.cause, category]) {
    const cause = code && Object.hasOwn(BLOCKER_CAUSE, code) ? BLOCKER_CAUSE[code] : undefined;
    if (cause) return cause;
  }
  return 'Other escalations';
}

function roundAction(task: TaskInfo, cause: WaitingCause): RoundAction | undefined {
  const park = task.parkedBlocker;
  if (park?.blockerType === 'gate-infrastructure') return 'gate';
  if (park?.blockerType === 'environmental' && park.causeDetail === 'auto-review-stranded') return 'review';
  if (task.integration?.failure?.replayAvailable) return 'integration';
  if (task.integration?.failure?.rebaseRecoveryAvailable) return 'rebase';
  if (cause === 'Integration' && task.integration?.failure?.code === 'gate-environment-failure') return 'integration';
  if (cause === 'Integration' || cause === 'Review infrastructure' || cause === 'Other escalations' || !park) return undefined;
  if (cause === 'Owner decision' || cause === 'Missing input') return 'continue';
  return 'requeue';
}

function identity(project: string | null | undefined, key: string | null | undefined): string {
  return JSON.stringify([project?.toLowerCase(), key?.toLowerCase()]);
}

function laneRows(queue: readonly DecisionQueueRow[], tasks: readonly TaskInfo[]): WaitingRow[] {
  const remaining = new Map(tasks.map(task => [identity(task.projectName, task.key ?? task.id), task]));
  const rows = queue.map(decision => {
    const { item } = decision;
    const key = attentionCard(item);
    const lookup = identity(item.project, key);
    const task = remaining.get(lookup);
    remaining.delete(lookup);
    return {
      id: item.id, key, project: item.project, title: decision.title, since: item.observedAt,
      reason: item.reason, plainReason: item.plainReason ?? item.reason, task, decision,
    };
  });
  return [...rows, ...Array.from(remaining, ([id, task]) => ({
    id, key: task.key ?? task.id, project: task.projectName, title: task.title,
    since: task.parkedBlocker?.parkedAt ?? task.enteredLaneAt ?? '', reason: task.parkedBlocker?.reason ?? '',
    plainReason: task.plainReason ?? (task.state === TaskState.HumanReview ? task.shortVersion : null) ?? task.parkedBlocker?.reason ?? '',
    task,
  }))];
}

export function decisionWaitingGroups(queue: readonly DecisionQueueRow[], lanes: GroupedJobs): WaitingPanel[] {
  const escalated = laneRows(queue.filter(row => row.spec.key === 'escalation'), lanes.escalated);
  const review = laneRows(queue.filter(row => ['human-review', 'concept-review'].includes(row.spec.key)), lanes.humanReview)
    .sort((a, b) => a.since.localeCompare(b.since) || a.id.localeCompare(b.id));
  const releases = laneRows(queue.filter(row => row.spec.key === 'release'), []);
  const other = queue.filter(row => !['escalation', 'human-review', 'concept-review', 'release'].includes(row.spec.key));
  const causes = new Map<WaitingCause, WaitingRow[]>();
  for (const row of escalated) {
    const cause = causeOf(row);
    const rows = causes.get(cause) ?? [];
    rows.push({ ...row, action: row.task ? roundAction(row.task, cause) : undefined });
    causes.set(cause, rows);
  }
  const groups: WaitingGroup[] = CAUSES.flatMap(title => {
    const rows = causes.get(title);
    return rows ? [{ title, rows }] : [];
  });
  const concepts = review.filter(row => row.decision?.spec.key === 'concept-review');
  const owner = review.filter(row => !concepts.includes(row) && row.decision?.item.ownerAcceptance);
  const deliveries = review.filter(row => !concepts.includes(row) && !owner.includes(row));
  const panels: WaitingPanel[] = [
    { key: 'escalated', title: laneName(TaskState.Escalated), count: escalated.length, groups },
    { key: 'human-review', title: laneName(TaskState.HumanReview), count: review.length, groups: [
      { title: OWNER_GROUP_TITLE, rows: owner, owner: true },
      { title: owner.length ? 'Other deliveries' : '', rows: deliveries },
      { title: 'Concept review', rows: concepts },
    ].filter(group => group.rows.length) },
  ];
  // A release is one answer that can start several cards, so these rows come first.
  if (releases.length) panels.unshift({ key: 'release', title: 'Pending releases', count: releases.length,
    groups: [{ title: '', rows: releases }] });
  const otherGroups = new Map<string, DecisionQueueRow[]>();
  for (const row of other) {
    const group = otherGroups.get(row.spec.label) ?? [];
    group.push(row);
    otherGroups.set(row.spec.label, group);
  }
  if (other.length) panels.push({ key: 'other', title: 'Other decisions', count: other.length,
    groups: Array.from(otherGroups, ([title, rows]) => ({ title, rows: laneRows(rows, []) })) });
  return panels;
}
