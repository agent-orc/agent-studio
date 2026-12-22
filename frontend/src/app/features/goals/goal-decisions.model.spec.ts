import { exampleDecision, exampleDecisions } from './testing/goal-page.fixture';
import { deciderLabel, hardLimitEscalations, isHardLimitEscalation, otherDecisions, problemPresentation, problemTarget,
  RECENT_DECISIONS } from './goal-decisions.model';

describe('goal decisions model', () => {
  it('recognises an open hard-limit escalation by its fixed recommendation', () => {
    expect(isHardLimitEscalation(exampleDecision({ choice: 'Hold the hard limit' }))).toBe(true);
    expect(isHardLimitEscalation(exampleDecision({ choice: 'Hold the hard limit', status: 'decided' }))).toBe(false);
    expect(isHardLimitEscalation(exampleDecision())).toBe(false);
    expect(hardLimitEscalations(exampleDecisions()).map(decision => decision.id)).toEqual(['DEC-MEMO-8']);
  });

  it('lists the other open decisions, then the recent decided ones', () => {
    const decided = Array.from({ length: RECENT_DECISIONS + 2 }, (_, index) =>
      exampleDecision({ id: `DEC-MEMO-${20 + index}`, status: index % 2 ? 'overridden' : 'decided' }));
    const { open, recent } = otherDecisions([...exampleDecisions(), ...decided]);
    expect(open.map(decision => decision.id)).toEqual(['DEC-MEMO-7']);
    expect(recent.map(decision => decision.id)).toEqual(['DEC-MEMO-9', 'DEC-MEMO-20', 'DEC-MEMO-21', 'DEC-MEMO-22', 'DEC-MEMO-23']);
  });

  it('presents problem kinds and their link targets', () => {
    expect(problemPresentation('escalated')).toEqual({ label: 'Escalated', tone: 'danger' });
    expect(problemPresentation('future-kind')).toEqual({ label: 'Future kind', tone: 'warning' });
    expect(problemTarget({ kind: 'red-gate', ref: 'MEMO-42', title: '', since: '', onIt: null })).toBe('card');
    expect(problemTarget({ kind: 'guardrail-breached', ref: 'MEMO-G2', title: '', since: '', onIt: null })).toBe('goal');
    expect(problemTarget({ kind: 'milestone-overdue', ref: 'M2', title: '', since: '', onIt: null })).toBeNull();
  });

  it('names who decided', () => {
    expect(deciderLabel('owner')).toBe('Owner');
    expect(deciderLabel('team-member')).toBe('Team member');
    expect(deciderLabel('orchestrator-engine')).toBe('Orchestrator engine');
    expect(deciderLabel(null)).toBe('Unknown');
  });
});
