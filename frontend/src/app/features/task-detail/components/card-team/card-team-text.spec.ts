import { describe, expect, it } from 'vitest';
import { conditionsNote, proofText, statementText, statementsNote } from './card-team-text';
import { OPEN_CONDITION, cardTeam, oldCardTeam, unreviewedCardTeam } from './testing/card-team-fixtures';

describe('card team text', () => {
  it('counts the statements by state', () => {
    expect(statementsNote(cardTeam().statements)).toBe('3 fit, 1 with an objection');
    expect(statementsNote(unreviewedCardTeam().statements)).toBe('4 wait');
    expect(statementsNote([{ ...cardTeam().statements[1], state: 'does-not-fit' }])).toBe('1 does not fit');
    expect(statementsNote([])).toBeNull();
  });

  it('counts only recorded conditions and says why there is no count', () => {
    expect(conditionsNote(cardTeam().conditions, true)).toBe('3 of 4 proven');
    expect(conditionsNote(oldCardTeam().conditions, true)).toBe('The last review did not record them');
    expect(conditionsNote(unreviewedCardTeam().conditions, false)).toBe('No review has checked them yet');
  });

  it('names the number of objections and the reason of an unaccepted proof', () => {
    expect(statementText({ state: 'objection', objections: 2 }).label).toBe('Fits, 2 objections');
    expect(statementText({ state: 'objection', objections: 1 }).label).toBe('Fits, one objection');
    expect(proofText({ ...OPEN_CONDITION, proof: 'A test.', reason: 'The delivery has no a.cs.' })).toBe('A test. The delivery has no a.cs.');
    expect(proofText({ ...OPEN_CONDITION, proof: null })).toBe('–');
  });
});
