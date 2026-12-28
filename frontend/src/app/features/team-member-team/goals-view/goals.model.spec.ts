import { describe, expect, it } from 'vitest';
import { GoalView, archivedGoals, goalStateLabel, goalStateTone, goalsProjectOf, goalsRoute, healthTone, lastStateChange, openGoals, teamMemberLabel, sortGuardrails, sortOutcomes, transitionLabel } from './goals.model';

const goal = (key: string, type: GoalView['type'], rank: number | null = null, filled = true): GoalView => ({
  key, type, title: key, state: type === 'guardrail' ? 'defined' : 'proposed', owner: 'quality-lead', responsible: { name: 'Quinn', filled }, contributors: [],
  measure: null, targetDate: null, health: null, heldAs: null, check: null, threshold: null, consequence: null,
  reviewDate: null, rank, hardLimit: false, continuesOutcome: null, history: [], lastStateChange: null, documents: [],
  path: `docs/goals/${key}.json`, revision: 'r1',
});

describe('goals model', () => {
  it('round-trips the team route id', () => {
    expect(goalsRoute('PROJ-002')).toBe('goals:PROJ-002');
    expect(goalsProjectOf(goalsRoute('Demo Project'))).toBe('Demo Project');
    expect(goalsProjectOf('dispatch:PROJ-002')).toBeNull();
    expect(goalsProjectOf('goals:')).toBeNull();
    expect(goalsProjectOf(null)).toBeNull();
    const encoded = encodeURIComponent(goalsRoute('PROJ-002'));
    expect(decodeURIComponent(encoded)).toBe('goals:PROJ-002');
  });

  it('orders Guardrails by rank with unranked last and Outcomes by key number', () => {
    const items = [goal('AGT-G10', 'outcome'), goal('AGT-G3', 'guardrail', 2), goal('AGT-G9', 'guardrail'),
      goal('AGT-G2', 'outcome'), goal('AGT-G1', 'guardrail', 1), goal('AGT-G11', 'guardrail', 3)];
    expect(sortGuardrails(items).map(g => g.key)).toEqual(['AGT-G1', 'AGT-G3', 'AGT-G11', 'AGT-G9']);
    expect(sortOutcomes(items).map(g => g.key)).toEqual(['AGT-G2', 'AGT-G10']);
  });

  it('puts goals without a responsible member first within Guardrails and Outcomes', () => {
    const items = [goal('AGT-G1', 'guardrail', 1), goal('AGT-G2', 'guardrail', 2, false), goal('AGT-G3', 'guardrail', 3, false),
      goal('AGT-G4', 'outcome'), goal('AGT-G5', 'outcome', null, false)];
    expect(sortGuardrails(items).map(g => g.key)).toEqual(['AGT-G2', 'AGT-G3', 'AGT-G1']);
    expect(sortOutcomes(items).map(g => g.key)).toEqual(['AGT-G5', 'AGT-G4']);
  });

  it('splits open goals from ended Outcomes, newest end first and an unknown date last (AGT-5558)', () => {
    const ended = (key: string, state: GoalView['state'], archivedAt: string | null) => ({ ...goal(key, 'outcome'), state, archivedAt });
    const items = [ended('AGT-G4', 'closed', null), ended('AGT-G5', 'achieved', '2026-12-01T09:00:00Z'), goal('AGT-G2', 'outcome'),
      ended('AGT-G6', 'dropped', '2026-12-03T09:00:00Z'), { ...goal('AGT-G7', 'outcome'), state: 'paused' as const }, goal('AGT-G1', 'guardrail', 1)];
    expect(openGoals(items).map(g => g.key)).toEqual(['AGT-G1', 'AGT-G2', 'AGT-G7']);
    expect(archivedGoals(items).map(g => g.key)).toEqual(['AGT-G6', 'AGT-G5', 'AGT-G4']);
  });

  it('maps states and health to labels and tones, unknown states to neutral', () => {
    expect(goalStateTone({ type: 'guardrail', state: 'healthy' })).toBe('success');
    expect(goalStateTone({ type: 'guardrail', state: 'at-risk' })).toBe('warning');
    expect(goalStateTone({ type: 'guardrail', state: 'breached' })).toBe('danger');
    expect(goalStateTone({ type: 'guardrail', state: 'defined' })).toBe('neutral');
    expect(goalStateTone({ type: 'outcome', state: 'active' })).toBe('info');
    expect(goalStateTone({ type: 'outcome', state: 'achieved' })).toBe('success');
    expect(goalStateTone({ type: 'outcome', state: 'dropped' })).toBe('neutral');
    expect(goalStateTone({ type: 'outcome', state: 'unknown' as never })).toBe('neutral');
    expect(goalStateLabel('at-risk')).toBe('At risk');
    expect(goalStateLabel('paused-for-review')).toBe('Paused for review');
    expect(healthTone('off-track')).toBe('danger');
    expect(teamMemberLabel('security-officer')).toBe('Security officer');
  });

  it('finds the last state change and ignores governance entries', () => {
    const created = { at: '2026-12-01T10:00:00Z', actor: 'Operator', reason: 'Seeded', from: null, to: 'defined' };
    const governance = { at: '2026-12-02T10:00:00Z', actor: 'Owner', reason: 'Rank', from: '2', to: '1', field: 'rank' };
    expect(lastStateChange({ lastStateChange: null, history: [created, governance] })).toBe(created);
    expect(lastStateChange({ lastStateChange: null, history: [governance] })).toBeNull();
    expect(transitionLabel(created)).toBe('Created as defined');
    expect(transitionLabel({ ...created, from: 'proposed', to: 'active' })).toBe('Proposed to active');
  });
});
