import { describe, expect, it } from 'vitest';
import { TeamMemberEntry, TeamMemberItem, isOpenTeamMemberItem, teamMemberItemStateTone, teamMemberCards, poolTotals } from './team-member-team.model';
const entry = (id: string, role: string): TeamMemberEntry => ({
  id, title: id, aspect: role, kind: 'team-member', revision: '1', adoptableRevision: null,
  descriptor: { charter: '', cadence: { report: 'P1D' }, budget: { tokensPerWeek: 100 },
    attributes: { focus: { security: 100 }, autonomy: 'A1', riskAppetite: 'low', thoroughness: 3, signalThreshold: 40 } },
  activation: { teamMemberId: id, roleId: role, state: 'active', descriptorRevision: '1',
    activationRevision: 1, attributes: { focus: { security: 100 }, autonomy: 'A1', riskAppetite: 'low', thoroughness: 3, signalThreshold: 40 },
    allowance: { tokensPerWeek: 100 }, history: [] },
});
const item = (teamMemberId: string, state: string, importance: number): TeamMemberItem => ({
  id: `${teamMemberId}-${state}`, teamMemberId, roleId: 'security', kind: 'finding', title: '', body: '',
  importance, state, createdAtUtc: '2026-11-12T00:00:00Z', impact: 5, urgency: 5, confidence: 1, floor: 0,
});
describe('team member team projection', () => {
  it('reconciles the pool from visible team member instances, including two in one role', () => {
    const entries = [entry('A', 'security'), entry('B', 'security')];
    const budget = { poolTokens: 400, usedTokens: 80, startUtc: '', endUtc: '', teamMembers: {
      A: { allowanceTokens: 100, usedTokens: 30 }, B: { allowanceTokens: 150, usedTokens: 50 },
    } };
    const cards = teamMemberCards(entries, budget, [], [], new Date('2026-11-13'));
    expect(cards).toHaveLength(2);
    expect(poolTotals(cards, budget.poolTokens)).toEqual({ used: 80, allocated: 250, unallocated: 150, pool: 400 });
  });
  it('ignores resolved Critical items when selecting the open acute signal', () => {
    const cards = teamMemberCards([entry('A', 'security')], null,
      [item('A', 'resolved', 97), item('A', 'open', 54)], [], new Date('2026-11-13'));
    expect(cards[0].highest).toBe(54);
  });
  it('keeps a deferred proposal open and decidable', () => {
    expect(['open', 'draft', 'deferred'].map(state => isOpenTeamMemberItem(item('A', state, 50)))).toEqual([true, true, true]);
    expect(['accepted', 'rejected', 'resolved'].map(state => isOpenTeamMemberItem(item('A', state, 50)))).toEqual([false, false, false]);
  });
  it('highlights an outstanding decision request and quiets its history', () => {
    const request = { ...item('A', 'open', 50), kind: 'decision-request' };
    expect(teamMemberItemStateTone(request)).toBe('warning');
    for (const state of ['accepted', 'rejected', 'deferred', 'unknown']) {
      expect(teamMemberItemStateTone({ ...request, state })).toBe('neutral');
    }
    expect(teamMemberItemStateTone(item('A', 'open', 50))).toBe('neutral');
  });
  it('keeps retired team members visible without marking their reports overdue', () => {
    const retired = entry('A', 'security');
    retired.activation!.state = 'retired';
    const cards = teamMemberCards([retired], null, [], [], new Date('2026-11-13'));
    expect(cards).toHaveLength(1);
    expect(cards[0].overdue).toBe(false);
  });
});
