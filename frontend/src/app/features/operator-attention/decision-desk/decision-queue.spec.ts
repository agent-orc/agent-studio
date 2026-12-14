import { describe, expect, it } from 'vitest';
import { decisionBatchCandidates, decisionQueue } from './decision-queue';
import type { OperatorAttentionItem } from '../models/operator-attention.model';

function review(cardKey: string, conceptReview = false): OperatorAttentionItem {
  return {
    id: `human-review.ready|alpha|${cardKey}`, type: 'human-review.ready', project: 'alpha', cardKey, cards: [cardKey],
    reason: 'Needs review.', observedAt: '2026-12-13T09:00:00Z', suggestedOperations: [], conceptReview,
  };
}

describe('decision queue', () => {
  it('keeps a concept review out of the Human review group answer (AGT-5018)', () => {
    const queue = decisionQueue([review('AGT-1'), review('AGT-2', true)]);

    expect(queue.find(row => row.item.cardKey === 'AGT-2')?.spec.key).toBe('concept-review');
    expect(decisionBatchCandidates(queue).map(candidate => candidate.jobId)).toEqual(['AGT-1']);
  });
});
