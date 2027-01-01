import { describe, expect, it } from 'vitest';
import { choiceOf, refusalOf } from './round-plan';

describe('the choices of "Run again"', () => {
  it('asks for confirmation even if the group has enough tokens in total', () => {
    const plan = {
      instanceIds: ['I1', 'I2'], estimatedTokens: 27_000, tokensLeft: 52_000, requiresConfirmation: true,
      memberBudgets: [{ instanceId: 'I1', roleId: 'review-lead', tokensLeft: 2_000 }, { instanceId: 'I2', roleId: 'quality-lead', tokensLeft: 50_000 }],
    };
    expect(choiceOf('all', plan)).toMatchObject({ overLimit: true, balances: plan.memberBudgets, each: 13_500 });
    expect(choiceOf('all', plan).balances.map(row => row.estimatedTokens)).toEqual([13_500, 13_500]);
    expect(choiceOf('changed', { ...plan, requiresConfirmation: false }).overLimit).toBe(false);
  });
});

describe('refusalOf', () => {
  it('reads the refusals of the contract', () => {
    const plan = { estimatedTokens: 5, tokensLeft: 1, instanceIds: ['I1'], memberBudgets: [{ instanceId: 'I1', roleId: 'review-lead', tokensLeft: 1 }] };
    expect(refusalOf({ errorCode: 'over-limit', ...plan })).toEqual({ kind: 'over-limit', plan: { ...plan, requiresConfirmation: true } });
    expect(refusalOf({ errorCode: 'run-active', runId: 'R' })).toEqual({ kind: 'active' });
    expect(refusalOf({ errorCode: 'nothing-to-run', error: 'x' })).toEqual({ kind: 'nothing' });
    expect(refusalOf({ errorCode: 'switched-off', error: 'The round is off.' })).toEqual({ kind: 'refused', message: 'The round is off.' });
  });

  it('has a sentence for an answer without one', () => {
    for (const body of [null, 'Bad gateway', { errorCode: 'over-limit' }]) expect(refusalOf(body)).toMatchObject({ kind: 'refused', message: expect.stringContaining('try again') });
  });
});
