import { describe, expect, it } from 'vitest';
import type { RunRecord } from '../../domain/tokens/run-timeline.model';
import type { TokenAnalysisCard, TokenAnalysisCardDetail, TokenAnalysisSlice } from '../../domain/tokens/token-analysis.model';
import { breakdownFromCardDetail, breakdownFromRun, medianDelta, usageCostLabel } from './usage-breakdown.util';

function slice(overrides: Partial<TokenAnalysisSlice>): TokenAnalysisSlice {
  return {
    kind: 'coding', model: 'claude-opus-4-7', level: 'high', cli: 'claude', host: 'local', day: '2026-12-13',
    input: 0, output: 0, cacheRead: 0, cacheWrite: 0, reasoning: null, costUsd: 0, priced: true, calls: 1,
    ...overrides,
  };
}

function card(overrides: Partial<TokenAnalysisCard> = {}): TokenAnalysisCard {
  return {
    project: 'Studio', jobId: 'job-1', key: 'AGT-1', title: 'Card', state: '6-completed', taskType: 'feature',
    tags: [], outcome: 'integrated', rounds: 1, inFlight: false, firstActivity: null, lastActivity: null,
    totalTokens: 0, costUsd: 0, costComplete: true, slices: [], ...overrides,
  };
}

describe('breakdownFromCardDetail', () => {
  const detail: TokenAnalysisCardDetail = {
    card: card({
      totalTokens: 200_000,
      costUsd: 1.5,
      costComplete: true,
      slices: [
        slice({ kind: 'coding', input: 20_000, cacheRead: 100_000, cacheWrite: 10_000, output: 20_000, reasoning: 8_000, costUsd: 1.1, calls: 6 }),
        slice({ kind: 'review-aspect', input: 10_000, cacheRead: 30_000, output: 5_000, costUsd: 0.3, calls: 3 }),
        slice({ kind: 'gate', model: 'gpt-5.5', input: 4_000, output: 1_000, costUsd: 0.1, priced: false, calls: 1 }),
      ],
    }),
    events: [
      { durationMs: 120_000 } as TokenAnalysisCardDetail['events'][number],
      { durationMs: null } as TokenAnalysisCardDetail['events'][number],
      { durationMs: 30_000 } as TokenAnalysisCardDetail['events'][number],
    ],
    freshness: { status: 'complete' },
    disclaimer: '',
  };

  it('sums tokens by kind, cache share, calls and duration from the analysis', () => {
    const value = breakdownFromCardDetail(detail, 'AGT-1 · usage');

    expect(value.totalTokens).toBe(200_000);
    expect(value.costLabel).toBe('$1.50');
    expect(value.parts.map(part => [part.kind, part.tokens])).toEqual([
      ['input', 34_000], ['cache-read', 130_000], ['cache-write', 10_000], ['output', 26_000],
    ]);
    expect(value.thinkingTokens).toBe(8_000);
    expect(value.cacheShare).toBeCloseTo(130_000 / 174_000);
    expect(value.calls).toBe(10);
    expect(value.durationMs).toBe(150_000);
  });

  it('gives one row per model with the steps it ran, its cost and share', () => {
    const value = breakdownFromCardDetail(detail, 'AGT-1 · usage');

    expect(value.models).toHaveLength(2);
    expect(value.models[0]).toMatchObject({ model: 'claude-opus-4-7', role: 'Coding run, Review aspect', tokens: 195_000, costLabel: '$1.40' });
    expect(value.models[0].share).toBeCloseTo(195_000 / 200_000);
    expect(value.models[1]).toMatchObject({ model: 'gpt-5.5', role: 'Gate', tokens: 5_000, costLabel: '$0.10+' });
  });

  it('leaves out thinking and duration when the analysis does not report them', () => {
    const value = breakdownFromCardDetail({ ...detail, card: card({ slices: [slice({ input: 10 })] }), events: [] }, 't');

    expect(value.thinkingTokens).toBeNull();
    expect(value.durationMs).toBeNull();
  });
});

describe('breakdownFromRun', () => {
  const run = {
    index: 2, durationSeconds: 270, trigger: 'review-finding',
    tokenSummary: {
      calls: 3, inputTokens: 1_000, outputTokens: 500, cacheReadTokens: 3_000, cacheCreationTokens: 500, totalTokens: 5_000,
      estimatedApiCostUsd: 0.25, allModelsPriced: false, lastModel: 'm', lastUpdate: null, hasModelMismatch: true,
      entries: [
        { ts: 'a', model: 'claude-opus-4-7', displayModel: 'Claude Opus 4.7', inputTokens: 1_000, outputTokens: 500, cacheReadTokens: 3_000, cacheCreationTokens: 0, estimatedApiCostUsd: 0.25, modelPriced: true },
        { ts: 'b', model: 'unknown-x', inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheCreationTokens: 500, modelPriced: false },
      ],
    },
  } as unknown as RunRecord;

  it('uses the run rollup with its duration and trigger as the role', () => {
    const value = breakdownFromRun(run, 'AGT-1 · Run #2', 'Fix after a review finding')!;

    expect(value.totalTokens).toBe(5_000);
    expect(value.costLabel).toBe('$0.25+');
    expect(value.durationMs).toBe(270_000);
    expect(value.calls).toBe(3);
    expect(value.modelMismatch).toBe(true);
    expect(value.models.map(row => [row.model, row.role, row.tokens])).toEqual([
      ['Claude Opus 4.7', 'Fix after a review finding', 4_500],
      ['unknown-x', 'Fix after a review finding', 500],
    ]);
    expect(value.models[1].costLabel).toBe('');
  });

  it('returns null for a run without usage', () => {
    expect(breakdownFromRun({ ...run, tokenSummary: null }, 't', 'r')).toBeNull();
  });
});

describe('medianDelta', () => {
  const peers = [100, 200, 300, 400].map((tokens, index) =>
    card({ jobId: `peer-${index}`, totalTokens: tokens * 1_000, taskType: 'feature' }));

  it('compares with the median of finished cards of the same project and type', () => {
    const cards = [
      ...peers,
      card({ jobId: 'running', totalTokens: 9_000_000, inFlight: true }),
      card({ jobId: 'bug', totalTokens: 9_000_000, taskType: 'bug' }),
      card({ jobId: 'other', project: 'Other', totalTokens: 9_000_000 }),
      card({ jobId: 'self', totalTokens: 1 }),
    ];
    const value = medianDelta(cards, { project: 'studio', jobId: 'self', taskType: 'Feature', totalTokens: 300_000 })!;

    expect(value.medianTokens).toBe(250_000);
    expect(value.delta).toBeCloseTo(0.2);
    expect(value.sampleSize).toBe(4);
    expect(value.basis).toBe('median of 4 finished feature cards, last 30 days');
  });

  it('offers no median with fewer than three comparable cards', () => {
    expect(medianDelta(peers.slice(0, 2), { project: 'Studio', jobId: 'x', taskType: 'feature', totalTokens: 10 })).toBeNull();
  });
});

describe('usageCostLabel', () => {
  it('marks a partly priced total as a lower bound and keeps no-price totals honest', () => {
    expect(usageCostLabel(1.2, 10, true)).toBe('$1.20');
    expect(usageCostLabel(1.2, 10, false)).toBe('$1.20+');
    expect(usageCostLabel(0, 10, false)).toBe('- no price data');
    expect(usageCostLabel(null, 0, true)).toBeNull();
  });
});
