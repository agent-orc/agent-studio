import {
  attentionCard, groupAttention, type AttentionClassSpec, type OperatorAttentionItem,
} from '../models/operator-attention.model';

export interface DecisionQueueRow {
  item: OperatorAttentionItem;
  spec: AttentionClassSpec;
  title: string;
  blocked: number | null;
}

export function decisionQueue(items: readonly OperatorAttentionItem[]): DecisionQueueRow[] {
  return groupAttention(items).flatMap(({ spec, items }) => items.map(item => ({
    item, spec,
    title: item.title || attentionCard(item) || spec.label,
    blocked: blockedCards(item),
  }))).sort((a, b) =>
    (b.blocked ?? 0) - (a.blocked ?? 0)
    || observedAt(a.item) - observedAt(b.item)
    || a.item.id.localeCompare(b.item.id));
}

function blockedCards(item: OperatorAttentionItem): number | null {
  // Other sources can attach cards as context, such as a repair card for a host
  // or a receipt for a branch. Those links do not enumerate work on hold.
  if (!['escalation.opened', 'human-review.ready', 'push.blocked', 'decision-card.opened'].includes(item.type)) {
    return null;
  }
  const cards = new Set(item.cards.map(key => key.trim().toLowerCase()).filter(Boolean));
  if (item.type === 'decision-card.opened') cards.delete(item.cardKey?.toLowerCase() ?? '');
  if (!cards.size && item.type !== 'decision-card.opened' && item.cardKey) cards.add(item.cardKey.toLowerCase());
  return cards.size || null;
}

function observedAt(item: OperatorAttentionItem): number {
  const observed = Date.parse(item.observedAt);
  return Number.isFinite(observed) ? observed : Number.MAX_SAFE_INTEGER;
}

export function reconcileDecision(queue: readonly DecisionQueueRow[], previous: {
  source: readonly DecisionQueueRow[];
  value: string | null;
} | undefined): string | null {
  const selected = previous?.value;
  if (selected && queue.some(row => row.item.id === selected)) return selected;
  const position = previous?.source.findIndex(row => row.item.id === selected) ?? -1;
  if (previous && position >= 0) {
    const next = previous.source.slice(position + 1).find(row =>
      queue.some(candidate => candidate.item.id === row.item.id));
    if (next) return next.item.id;
  }
  return queue[0]?.item.id ?? null;
}

/** Who may answer a previewed member (server `DecisionBatchAuthorities`). */
export type DecisionBatchAuthority = 'routine' | 'approval-sheet' | 'human-only' | 'refused';

/** One frozen member of `POST /api/tasks/batch-move/preview` (AGT-4309). */
export interface DecisionBatchMember {
  jobId: string;
  key: string;
  project: string;
  watchPath: string;
  title: string;
  state: string;
  revision: string;
  decisionKind: string;
  action: string;
  targetState: string;
  refusalSubtype: string;
  authority: DecisionBatchAuthority;
  headline: string;
  proposedReason: string;
  reservation: string | null;
  evidence: string | null;
  correlation: string | null;
}

export interface DecisionBatchPreview {
  checkedAtUtc: string;
  members: DecisionBatchMember[];
}

/** Members that answer alike: same project, decision kind, action, refusal subtype and authority path. */
export interface DecisionBatchGroup {
  key: string;
  project: string;
  decisionKind: string;
  action: string;
  refusalSubtype: string;
  authority: DecisionBatchAuthority;
  headline: string;
  members: DecisionBatchMember[];
}

/** The operator approval sheet (AGT-4018) accepts at most this many items. */
export const APPROVAL_SHEET_LIMIT = 25;

const AUTHORITY_ORDER: Record<DecisionBatchAuthority, number> = {
  routine: 0, 'approval-sheet': 1, 'human-only': 2, refused: 3,
};

/** Human Review occurrences that a group answer may cover, with the occurrence as correlation. */
export function decisionBatchCandidates(queue: readonly DecisionQueueRow[]) {
  return queue
    .filter(row => row.item.type === 'human-review.ready' && row.item.cardKey)
    .map(row => ({ jobId: row.item.cardKey!, project: row.item.project, correlation: row.item.id }));
}

export function decisionBatchGroups(members: readonly DecisionBatchMember[]): DecisionBatchGroup[] {
  const groups = new Map<string, DecisionBatchGroup>();
  for (const member of members) {
    const key = JSON.stringify([member.project, member.decisionKind, member.action, member.refusalSubtype, member.authority]);
    const group = groups.get(key) ?? {
      key, project: member.project, decisionKind: member.decisionKind, action: member.action,
      refusalSubtype: member.refusalSubtype, authority: member.authority, headline: member.headline, members: [],
    };
    group.members.push(member);
    groups.set(key, group);
  }
  return [...groups.values()].sort((a, b) =>
    AUTHORITY_ORDER[a.authority] - AUTHORITY_ORDER[b.authority]
    || b.members.length - a.members.length
    || a.key.localeCompare(b.key));
}

/** One selected or deselected member and what actually happened to it. */
export type DecisionBatchOutcome = 'applied' | 'skipped' | 'failed' | 'pending' | 'not-run' | 'deselected';

export interface DecisionBatchEntry {
  member: DecisionBatchMember;
  selected: boolean;
  reason: string;
}

export interface DecisionBatchJobResult {
  jobId: string;
  status: string;
  message: string | null;
  reason?: string | null;
  correlation?: string | null;
}

export interface DecisionBatchJob {
  id: string;
  status: 'queued' | 'running' | 'completed' | 'failed';
  total: number;
  succeeded: number;
  failed: number;
  skipped?: number;
  results: DecisionBatchJobResult[];
  message: string | null;
}

export interface DecisionBatchRow extends DecisionBatchEntry {
  outcome: DecisionBatchOutcome;
  cause: string | null;
}

/**
 * Pairs every member of a submitted group with its receipt. A job that
 * stopped early reports its untouched members as not run, with the job's
 * own message, so no selected card is left without an outcome.
 */
export function reconcileBatch(entries: readonly DecisionBatchEntry[], job: DecisionBatchJob | null): DecisionBatchRow[] {
  const byJob = new Map((job?.results ?? []).map(result => [result.correlation ?? result.jobId, result]));
  return entries.map(entry => {
    if (!entry.selected) return { ...entry, outcome: 'deselected', cause: 'Deselected before submission.' };
    const result = byJob.get(entry.member.correlation ?? entry.member.jobId) ?? byJob.get(entry.member.jobId);
    if (result) {
      const outcome: DecisionBatchOutcome = result.status === 'moved' ? 'applied'
        : result.status === 'skipped' ? 'skipped' : 'failed';
      return { ...entry, outcome, cause: outcome === 'applied' ? null : result.message || result.status };
    }
    if (job && (job.status === 'completed' || job.status === 'failed')) {
      return { ...entry, outcome: 'not-run', cause: job.message || 'The batch ended before this card ran.' };
    }
    return { ...entry, outcome: 'pending', cause: null };
  });
}

export function batchTotals(rows: readonly DecisionBatchRow[]): Record<DecisionBatchOutcome, number> {
  const totals: Record<DecisionBatchOutcome, number> = { applied: 0, skipped: 0, failed: 0, pending: 0, 'not-run': 0, deselected: 0 };
  for (const row of rows) totals[row.outcome]++;
  return totals;
}

/** The submitted group and its job, kept so a reload or lost response reconnects instead of resubmitting. */
export const DECISION_BATCH_STORAGE_KEY = 'studio.decision-desk.batch.v1';

export function readStoredDecisionBatch(): { idempotencyKey: string; jobId: string | null; entries: DecisionBatchEntry[] } | null {
  try {
    const raw = localStorage.getItem(DECISION_BATCH_STORAGE_KEY);
    const value = raw ? JSON.parse(raw) : null;
    return value && typeof value.idempotencyKey === 'string' && Array.isArray(value.entries) ? value : null;
  } catch {
    return null;
  }
}

export function hasStoredDecisionBatch(): boolean {
  return readStoredDecisionBatch() !== null;
}
