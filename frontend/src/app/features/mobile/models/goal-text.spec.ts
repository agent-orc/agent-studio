import { describe, expect, it } from 'vitest';
import type { DecideItem } from '../../decide';
import { goalCardText, goalSentence, goalsLead, nextStep, waitingItem } from './goal-text';
import type { TeamBrief, TeamGoal } from './team-brief';

const goal = (values: Partial<TeamGoal> = {}): TeamGoal =>
  ({ project: 'P', projectName: 'Alpha', key: 'A-G1', title: 'Goal', kind: 'goal', state: 'running', ...values });
const brief = (...goals: TeamGoal[]): TeamBrief =>
  ({ team: { state: 'working', canRenew: true, members: 1, workingMembers: 1 }, goals, members: [], activity: [] });
const item = (values: Partial<DecideItem>): DecideItem =>
  ({ occurrenceId: 'o', subjectKind: 'card', subjectKey: 'A-1', group: 'questions', title: 'T', shortText: '', waitingSince: '', ...values });

describe('goal texts', () => {
  it('counts the goals on track among the running ones, without limits', () => {
    expect(goalsLead(brief(goal(), goal({ state: 'at-risk' }), goal({ state: 'paused' }), goal({ kind: 'limit' })))).toBe('1 of 2 goals is on track.');
    expect(goalsLead(brief(goal(), goal(), goal({ state: 'stalled' })))).toBe('2 of 3 goals are on track.');
    expect(goalsLead(brief(goal()))).toBe('1 of 1 goal is on track.');
    expect(goalsLead(brief(goal({ state: 'proposed' })))).toBe('No goal runs right now.');
  });

  it('says on the card what the goal waits for, else its next step, else its state', () => {
    expect(goalCardText(goal({ waitsFor: 'When?', next: 'Move' }), true)).toBe('Waits for: When?');
    expect(goalCardText(goal({ next: 'Move' }), true)).toBe('Next: Move');
    expect(goalCardText(goal({ state: 'proposed' }), true)).toBe('The work has not started yet.');
  });

  it('puts the decision before the next step and names who takes it', () => {
    const waiting = goal({ state: 'waiting-for-owner', next: 'Move' });
    expect(nextStep(waiting, 'The owner', true)).toEqual({ title: 'Your decision', by: 'Then: Move' });
    expect(nextStep(waiting, 'The owner', false)?.title).toBe('A decision of the owner');
    expect(goalSentence(waiting, false)).toBe('This goal does not move until the owner decides.');
    expect(nextStep(goal({ next: 'Move' }), 'Quinn', true)).toEqual({ title: 'Move', by: 'By Quinn' });
    expect(nextStep(goal({ state: 'paused', next: 'Move' }), 'The owner', true)?.by).toBe('By you');
    expect(nextStep(goal(), 'Quinn', true)).toBeNull();
  });

  it('finds the waiting question by its record first, then by its card', () => {
    const byCard = item({ occurrenceId: 'card', cardKey: 'A-1' });
    const byRecord = item({ occurrenceId: 'record', subjectKind: 'record', subjectKey: 'DEC-1' });
    const waits = goal({ waitsForKeys: ['DEC-1', 'A-1'] });
    expect(waitingItem(waits, [byCard, byRecord])).toBe(byRecord);
    expect(waitingItem(waits, [byCard])).toBe(byCard);
    expect(waitingItem(waits, [item({ cardKey: 'A-2' })])).toBeNull();
    expect(waitingItem(goal(), [byCard])).toBeNull();
  });
});
