import { describe, expect, it } from 'vitest';
import { choiceOf, refusalOf } from './round-plan';

describe('the choices of "Run again"', () => {
  it('shows the tokens and what is left', () => {
    expect(choiceOf('all', { instanceIds: ['I1'], estimatedTokens: 84_000, tokensLeft: 120_000 }, 300_000))
      .toMatchObject({ overLimit: false, cost: '84k tokens. 120k of 300k are left today.' });
    expect(choiceOf('all', { estimatedTokens: 84_000, tokensLeft: 84_000 }, null)).toMatchObject({ overLimit: false, cost: '84k tokens. 84k are left today.' });
  });

  it('says how far a run goes above the limit', () => {
    expect(choiceOf('all', { estimatedTokens: 84_000, tokensLeft: 60_000 }, 300_000))
      .toMatchObject({ overLimit: true, cost: "84k tokens. That is 24k above today's limit. Your click allows it once." });
    expect(choiceOf('all', { estimatedTokens: 84_000, tokensLeft: 83_900 }, 300_000).cost).toContain('That is 1k above');
  });
});

describe('refusalOf', () => {
  it('reads the refusals of the contract', () => {
    expect(refusalOf({ errorCode: 'over-limit', estimatedTokens: 5, tokensLeft: 1 })).toEqual({ kind: 'over-limit', plan: { estimatedTokens: 5, tokensLeft: 1 } });
    expect(refusalOf({ errorCode: 'run-active', runId: 'R' })).toEqual({ kind: 'active' });
    expect(refusalOf({ errorCode: 'nothing-to-run', error: 'x' })).toEqual({ kind: 'nothing' });
    expect(refusalOf({ errorCode: 'switched-off', error: 'The round is off.' })).toEqual({ kind: 'refused', message: 'The round is off.' });
  });

  it('has a sentence for an answer without one', () => {
    for (const body of [null, 'Bad gateway', { errorCode: 'over-limit' }]) expect(refusalOf(body)).toMatchObject({ kind: 'refused', message: expect.stringContaining('try again') });
  });
});
