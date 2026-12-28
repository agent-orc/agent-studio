import { describe, expect, it } from 'vitest';
import type { TeamFacts } from '../../../domain/team/team-brief';
import { workNotice, workSentence, type WorkFacts } from './work-sentence';

// Friday, 25 December 2026, 07:30 on this computer's clock.
const now = new Date(2026, 11, 25, 7, 30);
const at = (day: number, hour: number) => new Date(2026, 11, day, hour).toISOString();
const facts = (values: Partial<WorkFacts> = {}): WorkFacts => ({ members: 8, working: 8, goals: 3, running: [], ...values });
const team = (values: Partial<TeamFacts> = {}): TeamFacts =>
  ({ state: 'working', permission: 'valid', canRenew: true, members: 8, workingMembers: 8, ...values });

describe('workSentence', () => {
  it.each([
    [facts({ running: ['Riley'], next: { name: 'Jordan', at: at(25, 8) } }), '8 members work on 3 goals. Riley is working now, Jordan starts at 08:00.'],
    [facts({ next: { name: 'Jordan', at: at(25, 8) } }), '8 members work on 3 goals. Jordan starts at 08:00.'],
    [facts({ next: { name: 'Jordan', at: at(28, 8) } }), '8 members work on 3 goals. Jordan starts on Monday at 08:00.'],
    [facts({ members: 1, working: 1, goals: 1 }), '1 member works on 1 goal. No run is planned.'],
    [facts({ goals: 0 }), '8 members have no goal yet. No run is planned.'],
  ])('says the five states of the card (%#)', (value, expected) => {
    expect(workSentence(value, now)).toBe(expected);
  });

  it.each([
    [facts({ running: ['Riley', 'Casey'] }), '8 members work on 3 goals. Riley and Casey are working now.'],
    [facts({ working: 5 }), '5 of 8 members work on 3 goals. No run is planned.'],
    [facts({ next: { name: 'Jordan', at: at(25, 7) } }), '8 members work on 3 goals. Jordan starts as soon as there is a free place.'],
  ])('stays true for several runs, a partly working team and a late run (%#)', (value, expected) => {
    expect(workSentence(value, now)).toBe(expected);
  });
});

describe('workNotice', () => {
  it('is silent while the team works', () => {
    expect(workNotice(team({ permissionEndsAt: at(30, 8) }), now)).toBeNull();
  });

  it('names the end of the permission and offers the renewal only to a person who may renew', () => {
    const ended = team({ state: 'standing-still', reason: 'permission-ended', permission: 'ended', since: at(23, 8) });
    expect(workNotice(ended, now)).toEqual({ label: 'Standing still since 23 December', action: 'renew',
      text: "The team's permission has ended. No member starts until you renew it." });
    expect(workNotice({ ...ended, canRenew: false }, now)).toEqual({ label: 'Standing still since 23 December', action: null,
      text: "The team's permission has ended. No member starts until the owner renews it." });
  });

  it('offers the renewal when the members paused after 30 days without a run', () => {
    const paused = team({ state: 'standing-still', reason: 'permission-paused', permission: undefined, since: at(23, 8) });
    expect(workNotice(paused, now)).toEqual({ label: 'Standing still since 23 December', action: 'renew',
      text: 'The members completed no run for 30 days, so they paused. No member starts until you renew the permission.' });
    expect(workNotice({ ...paused, canRenew: false }, now)?.action).toBeNull();
  });

  it('counts the hours before the permission ends', () => {
    const ending = (end: Date) => workNotice(team({ permission: 'ending', permissionEndsAt: end.toISOString() }), now);
    expect(ending(new Date(2026, 11, 26, 4, 50))).toEqual({ label: 'Permission ends soon', action: 'renew',
      text: "The team's permission ends in 21 hours. After that no member starts until you renew it." });
    expect(ending(new Date(2026, 11, 25, 8, 0))?.text).toContain('ends in less than an hour.');
  });

  it('offers no renewal when it would not help', () => {
    for (const reason of ['no-members', 'paused', 'not-onboarded', 'permission-missing', 'operator-stop'] as const)
      expect(workNotice(team({ state: 'standing-still', reason }), now)?.action).not.toBe('renew');
  });
});
