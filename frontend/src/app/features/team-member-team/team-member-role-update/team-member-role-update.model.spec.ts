import { describe, expect, it } from 'vitest';
import { roleFieldName, roleFieldSentences } from './team-member-role-update.model';

const say = (field: string, from?: unknown, to?: unknown) => roleFieldSentences({ field, from, to }, 'en-US');

describe('roleFieldSentences', () => {
  it.each([
    ['budget.tokensPerWeek', 40_000, 60_000, 'Asks for a higher weekly budget: 40,000 to 60,000 tokens'],
    ['budget.tokensPerWeek', 60_000, 40_000, 'Asks for a lower weekly budget: 60,000 to 40,000 tokens'],
    ['budget.sessionsPerWeek', 7, 10, 'Asks for a higher number of sessions per week: 7 to 10'],
    ['attributes.autonomy', 'A1', 'A2', 'Asks for a higher level of autonomy: propose to decide'],
    ['attributes.riskAppetite', 'medium', 'low', 'Asks for a lower risk appetite: medium to low'],
    ['operations', ['observe'], ['observe', 'team-member.pause', 'cards.create'], 'Asks for new rights: pause members, cards.create'],
    ['scope.areas', ['tests.gaps'], ['tests.gaps', 'access.credentials'], 'Asks for a wider scope: access.credentials'],
    ['skills', undefined, ['quality-review'], 'Asks for new skills: quality-review'],
    ['skills.quality-review.kind', 'skill', 'tool', 'Changes the kind of the skill quality-review: skill to tool'],
    ['startsActive', undefined, true, 'Asks to start without a shadow period'],
    ['settings', undefined, undefined, 'Your settings for this member no longer fit the revision'],
    ['model.thinking', 'medium', 'high', 'Changes the model thinking: medium to high'],
    ['cadence.dueAtLocal', undefined, '06:30', 'Changes the cadence due at local: none to 06:30'],
    ['fieldAddedLater', undefined, { nested: 1 }, 'Changes the field added later'],
  ])('names %s from %j to %j', (field, from, to, sentence) => {
    expect(say(field, from, to)).toEqual([sentence]);
  });

  it('names added and removed entries of one list, and a changed order', () => {
    expect(say('scope.areas', ['a', 'b'], ['b', 'c'])).toEqual(['Asks for a wider scope: c', 'Leaves these areas: a']);
    expect(say('floors', ['a', 'b'], ['b', 'a'])).toEqual(['Changes the order of the floors']);
  });

  it('names knowledge fields in running text', () => {
    expect(['charter', 'skills.quality-review.version'].map(roleFieldName)).toEqual(['charter', 'version of the skill quality-review']);
  });
});
