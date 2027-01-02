import type { CardCost, CardCostRecord } from '../../../../domain/tokens/card-cost.model';
import { costParts, costRow, emptyCost, usd } from './card-cost.util';

const record = (change: Partial<CardCostRecord> = {}): CardCostRecord => ({
  at: '2026-12-25T11:10:00Z', part: 'build', run: 1, step: null, model: 'Opus 5', written: 200_000, newInput: 600_000, readAgain: 4_000_000,
  costUsd: 10, containedInLater: false, containsEarlier: false, ...change,
});
const cost = (change: Partial<CardCost> = {}): CardCost => ({
  jobId: 'job', started: true, costUsd: 10, costComplete: true, subscription: false, costPer100LinesUsd: null, changedLines: null,
  parts: [{ part: 'build', costUsd: 7.5 }, { part: 'repairs', costUsd: 2.5 }, { part: 'reviews', costUsd: 0 }],
  records: [record()], reviews: [], reviewsCostUsd: 0, compared: [], comparedDays: 30, ...change,
});

describe('card cost texts', () => {
  it('writes amounts, and says when one is missing or too small to read', () => {
    expect([usd(1234.5), usd(0), usd(0.001), usd(null)]).toEqual(['$1,234.50', '$0.00', '<$0.01', '–']);
  });

  it('leaves out a part without cost', () => {
    expect(costParts(cost())).toEqual([
      { part: 'build', label: 'Build', cost: '$7.50', share: 75 },
      { part: 'repairs', label: 'Repairs and joining', cost: '$2.50', share: 25 },
    ]);
  });

  it('names an attempt by its number and a review by its step', () => {
    expect(costRow(record()).what).toBe('Attempt 1');
    expect(costRow(record({ run: null, step: 'aspect-code-quality' })).what).toBe('Code quality');
    expect(costRow(record({ run: null, step: null })).what).toBe('Other call');
    expect(costRow(record()).readAgain).toBe('4,000,000');
  });

  it('has a sentence for a card that has not started and for one without usage', () => {
    expect(emptyCost(cost())).toBeNull();
    expect(emptyCost(cost({ records: [], started: false }))).toContain('has not started');
    expect(emptyCost(cost({ records: [] }))).toContain('No usage is recorded');
  });
});
