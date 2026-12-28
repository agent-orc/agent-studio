import { describe, expect, it } from 'vitest';
import { lookHref, lookSummary } from './team-presentation';

describe('team presentation', () => {
  it('names the set of the team and the answer length of the member', () => {
    const team = { presentationStyle: { set: 'flowers' }, memberSettings: { mara: { presentation: { answerLength: { chat: 2, alert: 1 } } } } };
    expect(lookSummary(team, 'mara')).toBe('Flowers · Short');
    expect(lookSummary(team, 'noa')).toBe('Flowers');
    expect(lookSummary({ presentationStyle: { set: 'a later set' } }, 'mara')).toBe('Not chosen yet');
    expect(lookSummary({}, 'mara')).toBe('Not chosen yet');
  });

  it('addresses a team and a member', () => {
    expect(lookHref('P-1')).toMatch(/#\/apps\/look-and-voice\/P-1$/);
    expect(lookHref('P 1', 'a/b')).toMatch(/#\/apps\/look-and-voice\/P%201\/a%2Fb$/);
  });
});
