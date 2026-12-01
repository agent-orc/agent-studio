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

export function batchDecisionOccurrences(queue: readonly DecisionQueueRow[]): string[] {
  return queue.filter(({ item }) => item.type === 'human-review.ready' && item.project && item.cardKey)
    .map(({ item }) => item.id);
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
