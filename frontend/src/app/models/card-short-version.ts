import type { TaskInfo } from './task.model';

/** Older cards and cards awaiting a model keep their first planning sentence. */
export function cardShortVersion(card: Pick<TaskInfo, 'summary' | 'shortVersion'>): string {
  if (card.shortVersion?.trim()) return card.shortVersion.trim();
  const summary = typeof card.summary === 'string' ? card.summary.trim() : '';
  const first = summary.split(/(?<=[.!?。！？])\s+|(?<=[。！？])(?=\S)/u, 1)[0];
  return first.length <= 280 ? first : first.slice(0, 279).replace(/[\uD800-\uDBFF]$/u, '').trimEnd() + '…';
}
