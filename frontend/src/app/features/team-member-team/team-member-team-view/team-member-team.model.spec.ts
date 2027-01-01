import { describe, expect, it } from 'vitest';
import { instanceEntries, TeamMemberEntry, TeamMemberItem, type TeamMemberReport, goalBudgetLine, isOpenTeamMemberItem, teamMemberItemStateTone, teamMemberCards, poolTotals } from './team-member-team.model';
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
  it('assigns goal sessions to their team lead only and keeps them out of the member figures', () => {
    const goal = { instanceId: 'ws:A', teamMemberId: 'A', project: 'PROJ-002', key: 'AGT-G9', sessions: 5, tokens: 71_000 };
    const budget = { poolTokens: 400, usedTokens: 71_030, startUtc: '', endUtc: '', goals: [goal],
      teamMembers: { A: { allowanceTokens: 100, usedTokens: 30 }, B: { allowanceTokens: 150, usedTokens: 0 } } };
    const [lead, other] = teamMemberCards([entry('A', 'security'), entry('B', 'security')], budget, [], [], new Date('2026-11-13'));
    expect([lead.goals, lead.used, other.goals]).toEqual([[goal], 30, []]);
    expect(goalBudgetLine(goal)).toBe('Goal AGT-G9: 5 sessions, 71,000 tokens this week');
    expect(goalBudgetLine({ ...goal, sessions: 1, tokens: 900 })).toBe('Goal AGT-G9: 1 session, 900 tokens this week');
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
  it('starts the first report period with the activation and never calls a resting member overdue', () => {
    const now = new Date('2026-12-27T12:00:00Z');
    const overdue = (state: string, activatedAt: string, publishedAtUtc?: string) => {
      const member = entry('A', 'security');
      member.descriptor.cadence.report = 'P7D';
      Object.assign(member.activation!, { state, activatedAt });
      const reports = publishedAtUtc ? [{ id: 'r', teamMemberId: 'A', publishedAtUtc } as TeamMemberReport] : [];
      return teamMemberCards([member], null, [], reports, now)[0].overdue;
    };
    expect(overdue('active', '2026-12-27T11:59:00Z')).toBe(false);
    expect(overdue('active', '2026-12-19T12:00:00Z')).toBe(true);
    expect(overdue('active', '2026-11-01T12:00:00Z', '2026-12-26T12:00:00Z')).toBe(false);
    expect(overdue('active', '2026-11-01T12:00:00Z', '2026-12-10T12:00:00Z')).toBe(true);
    for (const state of ['paused', 'inactive', 'retired']) {
      expect(overdue(state, '2026-11-01T12:00:00Z', '2026-11-10T12:00:00Z')).toBe(false);
      expect(overdue(state, '2026-11-01T12:00:00Z')).toBe(false);
    }
  });
  it('keeps retired team members visible without marking their reports overdue', () => {
    const retired = entry('A', 'security');
    retired.activation!.state = 'retired';
    const cards = teamMemberCards([retired], null, [], [], new Date('2026-11-13'));
    expect(cards).toHaveLength(1);
    expect(cards[0].overdue).toBe(false);
  });
});

describe('instanceEntries', () => {
  it('keeps the fields that wait for the Owner with the member they belong to', () => {
    const role = { ...entry('quality-lead', 'quality-lead'), revision: '2', adoptableRevision: '2', needsOwner: [{ field: 'operations' }] };
    const first = { ...role.activation!, instanceId: 'prs_1' };
    const second = { ...role.activation!, instanceId: 'prs_2', needsOwner: [{ field: 'budget.tokensPerWeek', from: 1, to: 2 }] };
    const entries = instanceEntries([{ ...role, activation: first }], [first, second, { ...first, instanceId: 'prs_3' }]);
    expect(entries.map(row => row.needsOwner?.map(field => field.field))).toEqual([['operations'], ['budget.tokensPerWeek'], undefined]);
  });
});
