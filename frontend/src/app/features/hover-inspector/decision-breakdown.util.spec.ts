import { describe, expect, it } from 'vitest';
import {
  decisionCostView, decisionInspectorView, decisionKeysIn,
  type InspectedDecision, type InspectedDecisionCost,
} from './decision-breakdown.util';

function record(overrides: Partial<InspectedDecision> = {}): InspectedDecision {
  return {
    id: 'DEC-AGT-12',
    question: 'Which session model for team member chats?',
    status: 'decided',
    options: [
      { id: 'hybrid', label: 'Hybrid sessions' },
      { id: 'api', label: 'API everywhere' },
      { id: 'cli', label: 'CLI everywhere' },
    ],
    choice: 'hybrid',
    reasons: 'Fast locally and compliant when hosted.',
    deciders: [
      { kind: 'team-member', identity: 'Chief of staff', verdict: 'hybrid', atUtc: '2026-12-13T10:00:00Z', shadow: false, model: 'claude-opus-4-7', thinkingLevel: 'high' },
      { kind: 'team-member', identity: 'Security counsel', verdict: 'hybrid', atUtc: '2026-12-13T10:01:00Z', shadow: false, model: 'gpt-5.5' },
    ],
    timeline: [
      { atUtc: '2026-12-13T10:00:00Z', teamDecision: { flow: 'f1', role: 'start', decisionKind: 'architecture', right: 'with-second-opinion', teamVersion: 'v3', shadow: false } },
      { atUtc: '2026-12-13T10:00:00Z', choice: 'hybrid', deciders: [], teamDecision: { flow: 'f1', role: 'first', decisionKind: 'architecture', right: 'with-second-opinion', teamVersion: 'v3', shadow: false } },
      {
        atUtc: '2026-12-13T10:01:00Z', choice: 'hybrid', reasons: 'Agrees.',
        deciders: [{ kind: 'team-member', identity: 'Security counsel', verdict: 'hybrid', atUtc: '2026-12-13T10:01:00Z', shadow: false }],
        teamDecision: { flow: 'f1', role: 'second-opinion', decisionKind: 'architecture', right: 'with-second-opinion', teamVersion: 'v3', shadow: false },
      },
    ],
    versions: [{ kind: 'team-member', id: 'chief-of-staff', version: 'v3' }, { kind: 'rule', id: 'sessions', version: 'a'.repeat(40) }],
    ...overrides,
  } as InspectedDecision;
}

describe('decisionKeysIn', () => {
  it('finds distinct decision keys by their pattern and ignores look-alikes', () => {
    expect(decisionKeysIn('See DEC-AGT-12 and DEC-INST-3, again DEC-AGT-12; not DEC-12 or AGT-12.')).toEqual(['DEC-AGT-12', 'DEC-INST-3']);
    expect(decisionKeysIn(null)).toEqual([]);
  });
});

describe('decisionInspectorView', () => {
  it('shows question, chosen and rejected options, reason, decider, mode, second opinion, models and pins', () => {
    const view = decisionInspectorView(record());

    expect(view).toMatchObject({
      id: 'DEC-AGT-12',
      href: '#/decisions/DEC-AGT-12',
      status: 'Decided',
      statusTone: 'success',
      chosen: 'Hybrid sessions',
      reason: 'Fast locally and compliant when hosted.',
      decider: 'Chief of staff (Team member)',
      mode: 'With second opinion',
      secondOpinion: 'Security counsel · Hybrid sessions · Agrees.',
      models: 'claude-opus-4-7 · high, gpt-5.5',
    });
    expect(view.rejected).toEqual(['API everywhere', 'CLI everywhere']);
    expect(view.versions).toEqual(['Team member chief-of-staff @ v3', 'Rule sessions @ aaaaaaaaaaaa']);
  });

  it('leaves out what an open record without team flow does not have', () => {
    const view = decisionInspectorView(record({
      status: 'open', choice: null, reasons: null, timeline: [], versions: undefined,
      deciders: [{ kind: 'owner', identity: 'owner', verdict: '', atUtc: '', shadow: false }],
    }));

    expect(view).toMatchObject({ status: 'Open', statusTone: 'warning', chosen: null, reason: null, secondOpinion: null, models: null, mode: 'Owner decision' });
    expect(view.rejected).toEqual([]);
    expect(view.versions).toEqual([]);
  });
});

describe('decisionCostView', () => {
  const usage = (tokens: number, listUsd: number | null, calls: number) =>
    ({ calls, tokens, listUsd, missingUsage: 0, unpricedTokens: 0 });

  it('names the making cost and the measured impact', () => {
    const cost: InspectedDecisionCost = {
      decisionId: 'DEC-AGT-12',
      ledgerAvailable: true,
      making: { total: usage(44_000, 0.31, 3), byDecider: [] },
      waiting: { affectedCards: 2, totalMilliseconds: 5_400_000, cards: [
        { card: 'AGT-1', link: '', milliseconds: 1, held: true }, { card: 'AGT-2', link: '', milliseconds: 1, held: false },
      ] },
      consequences: { total: usage(120_000, 0.9, 5), items: [{ kind: 'card', id: 'AGT-1', link: '', usage: usage(120_000, 0.9, 5) }] },
      aftermath: [{ card: 'AGT-1', link: '', reviewOutcome: 'accepted', reviewedAt: null, linkedBugs: ['AGT-9'] }],
    };
    const view = decisionCostView(cost);

    expect(view.making).toBe('44.0k tok · $0.31 · 3 calls');
    expect(view.impact).toEqual([
      'Held 2 cards for 1h 30m, 1 still waiting',
      '1 follow-up run: 120.0k tok · $0.90 · 5 calls',
      'Review after: AGT-1 accepted',
      'Linked bugs: AGT-9',
    ]);
  });
});
