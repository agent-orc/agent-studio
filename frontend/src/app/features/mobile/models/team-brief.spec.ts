import { describe, expect, it } from 'vitest';
import {
  budgetPercent, goalProgress, goalSince, goalState, lastRunText, limitText, memberRole, memberState, momentText, nextRunText, permissionState,
  readTeamBrief, renewalTexts, responsibleOf, sessionText, stepBar, stepDate, targetPath, teamLead, teamNotice, type TeamBrief, type TeamFacts, type TeamGoal, type TeamMember,
} from './team-brief';

const now = new Date(2026, 11, 27, 10, 0);
const at = (hours: number) => new Date(now.getTime() + hours * 3_600_000).toISOString();
const facts = (values: Partial<TeamFacts>): TeamFacts => ({ state: 'working', canRenew: true, members: 8, workingMembers: 8, ...values });
const goal = (values: Partial<TeamGoal>): TeamGoal =>
  ({ project: 'P', projectName: 'Alpha', key: 'A-G1', title: 'Goal', kind: 'goal', state: 'running', ...values });
const member = (values: Partial<TeamMember>): TeamMember =>
  ({ id: 'prs_1', name: 'Quinn', role: 'Product manager', department: 'product', state: 'working', ...values });

describe('team brief texts', () => {
  it('names days near today and dates further away', () => {
    expect([momentText(at(-3), now), momentText(at(-24), now), momentText(at(21), now), momentText(at(-96), now), momentText(at(24 * 20), now)])
      .toEqual(['today 07:00', 'yesterday 10:00', 'tomorrow 07:00', '23 December', '16 January 2027']);
    expect(momentText('nonsense', now)).toBe('');
  });

  it('sums the team up in one sentence', () => {
    const brief = (team: Partial<TeamFacts>): TeamBrief => ({ team: facts(team), goals: [], members: [], activity: [] });
    expect(teamLead(brief({}))).toBe('Eight members work for you.');
    expect(teamLead(brief({ members: 12, canRenew: false }))).toBe('12 members work.');
    expect(teamLead(brief({ members: 1 }))).toBe('One member works for you.');
    expect(teamLead(brief({ state: 'partly-working', workingMembers: 6 }))).toBe('6 of 8 members work.');
    expect(teamLead(brief({ state: 'standing-still' }))).toBe('None of the 8 members works now.');
    expect(teamLead(brief({ members: 0 }))).toBe('No member is in the team.');
  });

  it('shows the notice when the team stands still or its permission ends, and the button only where it helps', () => {
    expect(teamNotice(facts({ permission: 'valid' }), now)).toBeNull();
    const ended = facts({ state: 'standing-still', reason: 'permission-ended', permission: 'ended', since: at(-96) });
    expect(teamNotice(ended, now)).toEqual({ title: 'The team stands still since 23 December', renew: true,
      text: 'The permission of the members ended. They start again after you renew it.' });
    expect(teamNotice({ ...ended, canRenew: false }, now)).toMatchObject({ renew: false, text: expect.stringContaining('the owner renews it') });
    expect(teamNotice(facts({ permission: 'ending', permissionEndsAt: at(8) }), now)).toMatchObject({ title: 'The permission ends today 18:00', renew: true });
    expect(teamNotice(facts({ state: 'partly-working', permission: 'ended', since: at(-24) }), now))
      .toMatchObject({ title: 'Some members stand still since yesterday', renew: true });
    for (const reason of ['paused', 'not-onboarded', 'operator-stop', 'permission-missing'] as const)
      expect(teamNotice(facts({ state: 'standing-still', reason }), now)?.renew).toBe(false);
    expect(teamNotice(facts({ state: 'standing-still', reason: 'no-members' }), now)).toBeNull();
    expect(teamNotice(facts({ state: 'partly-working', reason: 'paused', permission: 'valid' }), now)).toBeNull();
  });

  it.each([
    [{ permission: 'valid', permissionEndsAt: at(100) }, 'success', 'Ends 31 December'],
    [{ permission: 'ending', permissionEndsAt: at(23) }, 'warning', 'Ends tomorrow, 09:00'],
    // A copy on the device that is older than the end.
    [{ permission: 'ending', permissionEndsAt: at(-1) }, 'warning', 'Ended today, 09:00'],
    [{ permission: 'ended', permissionEndsAt: at(-96), state: 'standing-still' }, 'warning', 'Ended 23 December'],
    [{ permission: 'ended', permissionEndsAt: at(-96), state: 'partly-working' }, 'warning', 'Ended for some members'],
    [{ permission: 'valid' }, 'success', 'Holds until you end it'],
    [{ permission: 'valid', canRenew: false }, 'success', 'Holds until the owner ends it'],
    [{ reason: 'permission-paused' }, 'warning', 'Paused'],
    [{ reason: 'permission-missing' }, 'warning', 'Missing'],
    [{ reason: 'paused' }, 'neutral', 'Not in use now'],
  ] as const)('names the state of the permission %j', (team, tone, label) => {
    expect(permissionState(facts(team), now)).toEqual({ tone, label });
  });

  it('has no permission to show without a member', () => {
    expect(permissionState(facts({ members: 0 }), now)).toBeNull();
  });

  it.each([
    ['goal-check', 'The move', 'Checks the goal “The move” now'], ['goal-check', undefined, 'Checks a goal now'],
    ['weekly-look', 'Alpha', 'Takes the weekly look at Alpha now'], ['regular-look', undefined, 'Takes a regular look now'],
    ['second-try', 'Alpha', 'Tries the last work again now'], ['asked', 'Alpha', 'Works on a request of a person now'], ['new-kind', 'Alpha', 'Works now'],
  ] as const)('says what a member does in the session %s about %s', (kind, target, text) => {
    expect(sessionText(member({ session: { at: at(0), kind, ...(target ? { target } : {}) } }))).toBe(text);
  });

  it('names who is responsible, also without a name or a member', () => {
    expect(responsibleOf({ filled: true, name: 'Quinn', role: 'quality-lead' })).toEqual({ name: 'Quinn', role: 'quality-lead' });
    expect(responsibleOf({ filled: true, name: 'Owner' })).toEqual({ name: 'Owner', role: '' });
    expect(responsibleOf({ filled: false, role: 'quality-lead' }).name).toBeNull();
  });

  it.each([
    ['7-days', 'Renew for 7 days', 'The permission is renewed for 7 days.', 'The members get their permission for 7 more days. This needs your second factor.'],
    ['30-days', 'Renew for 30 days', 'The permission is renewed for 30 days.', 'The members get their permission for 30 more days. This needs your second factor.'],
    ['90-days', 'Renew for 90 days', 'The permission is renewed for 90 days.', 'The members get their permission for 90 more days. This needs your second factor.'],
    ['until-ended', 'Continue the team', 'The team works until you end it.', 'The members may work until you end it. This needs your second factor.'],
    [undefined, 'Renew the permission', 'The permission is renewed.', 'The members get their permission again. This needs your second factor.'],
  ] as const)('names the duration %s in the renewal', (duration, button, renewed, sheet) => {
    expect(renewalTexts(duration)).toEqual({ button, renewed, sheet });
  });

  it('says that members paused because they did nothing, and who continues them', () => {
    const idle = 'The members completed no run for 30 days, so they paused. They start again after ';
    const whole = facts({ state: 'standing-still', reason: 'permission-paused', permissionDuration: 'until-ended', since: at(-96) });
    const some = facts({ ...whole, state: 'partly-working', permission: 'valid', workingMembers: 6 });
    expect(teamNotice(whole, now)).toEqual({ title: 'The team stands still since 23 December', text: `${idle}you continue them.`, renew: true });
    expect(teamNotice(some, now)).toEqual({ title: 'Some members paused', text: `${idle}you continue them.`, renew: true });
    expect(teamNotice({ ...whole, canRenew: false }, now)).toMatchObject({ text: `${idle}the owner continues them.`, renew: false });
    expect(teamNotice({ ...some, canRenew: false }, now))
      .toEqual({ title: 'Some members paused', text: `${idle}the owner continues them.`, renew: false });
    expect(memberState(member({ state: 'permission-paused' }))).toEqual({ tone: 'warning', label: 'Paused' });
  });

  it('describes goals, limits and steps', () => {
    expect(goalState(goal({ state: 'waiting-for-owner' }), true).label).toBe('Waits for you');
    expect(goalState(goal({ state: 'waiting-for-owner' }), false).label).toBe('Waits for the owner');
    expect(goalProgress(goal({ steps: 5, stepsDone: 3, next: 'Next step', waitsFor: 'A date' }))).toBe('3 of 5 steps. Next: A date');
    expect(goalProgress(goal({ steps: 0 }))).toBe('No steps yet.');
    expect([goalSince(goal({ since: at(-96) }), now), goalSince(goal({ since: at(-96), state: 'stalled' }), now)]).toEqual(['', 'since 23 December']);
    expect(stepBar(goal({ steps: 3, stepsDone: 1 })).map(step => step.done)).toEqual([true, false, false]);
    expect(limitText(goal({ kind: 'limit', state: 'at-risk', threshold: '2 seconds', trend: 'worsening' }), true)).toBe('Now at risk, getting worse. Limit: 2 seconds');
    expect(limitText(goal({ kind: 'limit', state: 'defined' }), true)).toBe('Now not checked yet. No limit is set yet');
    expect(stepDate({ title: '', due: '2026-12-22', state: 'planned' }, now)).toBe('Planned for 22 December');
  });

  it('describes a member, its last and next run and its budget', () => {
    expect(memberRole(member({}))).toBe('product manager');
    expect(memberRole(member({ name: 'Product manager · Alpha' }))).toBeNull();
    expect(sessionText(member({}))).toBeNull();
    expect(lastRunText(member({ lastRun: { at: at(-3), text: 'Done.' } }), now)).toBe('Done. Today 07:00');
    expect(lastRunText(member({}), now)).toBe('No result yet');
    expect(nextRunText(member({ nextRunAt: at(21) }), now)).toBe('Next run: tomorrow 07:00');
    expect(nextRunText(member({ nextRunAt: at(-1) }), now)).toContain('free place');
    expect(nextRunText(member({}), now)).toContain('when there is work');
    expect(nextRunText(member({ state: 'paused' }), now)).toContain('stands still');
    const budget = (used: number, allowance: number) => budgetPercent({ member: member({}), purpose: '', results: [], budget: { used, allowance } });
    expect([budget(26, 100), budget(300, 100), budget(1, 0)]).toEqual([26, 300, null]);
  });

  it('opens a goal and a document, not a card, and refuses an answer that is no team', () => {
    const target = { title: 'T', project: 'P', key: 'K' };
    expect(targetPath({ ...target, kind: 'goal' })).toEqual({ page: 'team', subPath: ['goal', 'P', 'K'] });
    expect(targetPath({ ...target, kind: 'document' })).toEqual({ page: 'read', subPath: ['P', 'K'] });
    expect(targetPath({ ...target, kind: 'card' })).toEqual({ page: 'card', subPath: ['K'] });
    expect(readTeamBrief([])).toBeNull();
    expect(readTeamBrief(null)).toBeNull();
  });
});
