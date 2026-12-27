import { describe, expect, it } from 'vitest';
import {
  budgetPercent, goalProgress, goalSince, goalState, lastRunText, limitText, memberTitle, momentText, nextRunText, readTeamBrief, stepBar,
  stepDate, targetPath, teamLead, teamNotice, type TeamBrief, type TeamFacts, type TeamGoal, type TeamMember,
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
    const brief = (team: Partial<TeamFacts>, goals: TeamGoal[] = [goal({}), goal({}), goal({ kind: 'limit' })]): TeamBrief =>
      ({ team: facts(team), goals, members: [], activity: [] });
    expect(teamLead(brief({}))).toBe('8 members work on 2 goals.');
    expect(teamLead(brief({ members: 1 }, []))).toBe('1 member works.');
    expect(teamLead(brief({ state: 'partly-working', workingMembers: 6 }))).toBe('6 of 8 members work on 2 goals.');
    expect(teamLead(brief({ state: 'standing-still' }))).toBe('None of the 8 members works now.');
    expect(teamLead(brief({ members: 0 }))).toBe('No member is in the team.');
  });

  it('shows the notice when the team stands still or its permission ends, and the button only where it helps', () => {
    expect(teamNotice(facts({ permission: 'valid' }), now)).toBeNull();
    const ended = facts({ state: 'standing-still', reason: 'permission-ended', permission: 'ended', since: at(-96) });
    expect(teamNotice(ended, now)).toEqual({ title: 'The team stands still since 23 December', renew: true,
      text: 'The permission of the members ended after seven days. They start again after you renew it.' });
    expect(teamNotice({ ...ended, canRenew: false }, now)).toMatchObject({ renew: false, text: expect.stringContaining('the owner renews it') });
    expect(teamNotice(facts({ permission: 'ending', permissionEndsAt: at(8) }), now)).toMatchObject({ title: 'The permission ends today 18:00', renew: true });
    expect(teamNotice(facts({ state: 'partly-working', permission: 'ended', since: at(-24) }), now))
      .toMatchObject({ title: 'Some members stand still since yesterday', renew: true });
    for (const reason of ['paused', 'not-onboarded', 'operator-stop', 'permission-missing'] as const)
      expect(teamNotice(facts({ state: 'standing-still', reason }), now)?.renew).toBe(false);
    expect(teamNotice(facts({ state: 'standing-still', reason: 'no-members' }), now)).toBeNull();
    expect(teamNotice(facts({ state: 'partly-working', reason: 'paused', permission: 'valid' }), now)).toBeNull();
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
    expect(memberTitle(member({}))).toBe('Quinn, product manager');
    expect(memberTitle(member({ name: 'Product manager · Alpha' }))).toBe('Product manager · Alpha');
    expect(lastRunText(member({ lastRun: { at: at(-3), text: 'Done.' } }), now)).toBe('Done. Today 07:00');
    expect(lastRunText(member({}), now)).toBe('No result yet');
    expect(nextRunText(member({ nextRunAt: at(21) }), now)).toBe('Next run: tomorrow 07:00');
    expect(nextRunText(member({ nextRunAt: at(-1) }), now)).toContain('free place');
    expect(nextRunText(member({}), now)).toContain('when there is work');
    expect(nextRunText(member({ state: 'paused' }), now)).toContain('stands still');
    const budget = (used: number, allowance: number) => budgetPercent({ member: member({}), purpose: '', results: [], budget: { used, allowance } });
    expect([budget(26, 100), budget(300, 100), budget(1, 0)]).toEqual([26, 100, 0]);
  });

  it('opens a goal and a document, not a card, and refuses an answer that is no team', () => {
    const target = { title: 'T', project: 'P', key: 'K' };
    expect(targetPath({ ...target, kind: 'goal' })).toEqual({ page: 'team', subPath: ['goal', 'P', 'K'] });
    expect(targetPath({ ...target, kind: 'document' })).toEqual({ page: 'read', subPath: ['P', 'K'] });
    expect(targetPath({ ...target, kind: 'card' })).toBeNull();
    expect(readTeamBrief([])).toBeNull();
    expect(readTeamBrief(null)).toBeNull();
  });
});
