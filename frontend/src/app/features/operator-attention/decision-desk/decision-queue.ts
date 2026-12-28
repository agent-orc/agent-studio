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
  if (item.pendingRelease) return item.pendingRelease.readyCount || null;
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

/**
 * Human Review occurrences that a group answer may cover, with the occurrence as correlation.
 * A concept review is approved on its card, where approval also creates its cards (AGT-5018).
 * A card that only the Owner may accept has its own group (AGT-5490).
 */
export function decisionBatchCandidates(queue: readonly DecisionQueueRow[]) {
  return queue
    .filter(row => row.item.type === 'human-review.ready' && row.item.cardKey && !row.item.conceptReview
      && !row.item.ownerAcceptance)
    .map(row => ({ jobId: row.item.cardKey!, project: row.item.project, correlation: row.item.id }));
}

/** The submitted group and its job, kept so a reload or lost response reconnects instead of resubmitting. */
export const DECISION_BATCH_STORAGE_KEY = 'studio.decision-desk.batch.v1';

export function readStoredDecisionBatch(): { idempotencyKey: string; jobId: string | null; entries: unknown[] } | null {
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
