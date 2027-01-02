import { describe, expect, it } from 'vitest';
import { reconcileBatch, type DecisionBatchEntry, type DecisionBatchJob } from './decision-batch.model';

describe('reconcileBatch', () => {
  const entry = (jobId: string): DecisionBatchEntry => ({
    member: { jobId, correlation: null } as DecisionBatchEntry['member'], selected: true, reason: 'Retry.',
  });
  const job = (results: DecisionBatchJob['results']): DecisionBatchJob => ({
    id: 'batch-1', status: 'completed', total: results.length, succeeded: 0, failed: 0, results, message: null,
  });

  it('shows what an applied move could not do and stays silent for an ordinary one (AGT-5487)', () => {
    const sentence = 'This delivery is already being merged into develop. Moving the card does not stop it.';
    const rows = reconcileBatch(['merged', 'plain', 'refused'].map(entry), job([
      { jobId: 'merged', status: 'moved', message: sentence },
      { jobId: 'plain', status: 'moved', message: null },
      { jobId: 'refused', status: 'conflict', message: null },
    ]));

    expect(rows.map(row => [row.outcome, row.cause])).toEqual([
      ['applied', sentence], ['applied', null], ['failed', 'conflict'],
    ]);
  });
});
