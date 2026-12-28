import { describe, expect, it } from 'vitest';
import type { DecideItem } from '../../../../decide';
import type { TeamBrief, TeamFacts } from '../../../models/team-brief';
import type { NowResponse } from '../../now/models/now.model';
import type { ReadingItem } from '../../read/models/reading-item';
import {
  greeting, headline, joinedState, leadText, operationsLine, otherDecisions, shownNeeds, todayChanges, todayGoals, todayNeeds, type TodayFacts,
  type TodaySeen,
} from './today-text';

const NOW = new Date(2026, 11, 28, 9, 0);
const HOUR = 3_600_000;
const at = (hours: number) => new Date(NOW.getTime() + hours * HOUR).toISOString();
const item = (id: string, heldCards?: number): DecideItem => ({
  occurrenceId: id, subjectKind: 'card', subjectKey: id, group: 'questions', title: `Question ${id}`, shortText: '', waitingSince: at(-50), heldCards,
});
const TEAM: TeamFacts = { state: 'working', canRenew: true, members: 4, workingMembers: 4, permission: 'valid', permissionEndsAt: at(80) };
const STATE: NowResponse = {
  at: at(0), timeZone: 'UTC', health: { state: 'good', problems: [] }, counts: { running: 6, waiting: 11, inReview: 2, finishedToday: 5 },
  days: [{ date: '2026-12-26', finished: 7 }, { date: '2026-12-27', finished: 12 }, { date: '2026-12-28', finished: 5 }],
  running: [], version: { name: '96', switchedAt: at(-3), healthy: true }, subscriptions: [], unavailable: [],
};
const BROKEN: NowResponse = { ...STATE, health: { state: 'broken', problems: [{ level: 'broken', text: 'An app of Website is not reachable.', target: '#/x' }] } };
const CALM: TodayFacts = { needs: 0, loading: false, incomplete: false, stale: false, now: STATE };
const SEEN: TodaySeen = { at: NOW.getTime() - 14 * HOUR, read: {}, day: { at: NOW.getTime() - 14 * HOUR, date: '2026-12-27', finished: 3 }, steps: { 'P/G1': 2, 'P/G2': 1 } };

describe('what needs the person', () => {
  it('takes questions that hold cards, the most cards first', () => {
    const needs = todayNeeds([item('a'), item('b', 1), item('c', 4)], TEAM, NOW);
    expect(needs.map(need => [need.title, need.why])).toEqual([
      ['Question c', '4 cards wait for it. Open for 2 days.'], ['Question b', '1 card waits for it. Open for 2 days.'],
    ]);
  });

  it('adds the permission of the team in its last 24 hours, always among the two shown', () => {
    const ending = { ...TEAM, permission: 'ending' as const, permissionEndsAt: at(23) };
    const needs = todayNeeds([item('a', 3), item('b', 2)], ending, NOW);
    expect(shownNeeds(needs).map(need => need.id)).toEqual(['a', 'permission']);
    expect(needs[1].why).toBe('The permission ends tomorrow, 08:00. Then the team stops.');
    expect(todayNeeds([], { ...ending, permissionEndsAt: at(25) }, NOW)).toEqual([]);
    expect(todayNeeds([], { ...ending, canRenew: false }, NOW)).toEqual([]);
  });

  it('says that the permission ended, also from an older answer', () => {
    const ended = { ...TEAM, state: 'standing-still' as const, permission: 'ended' as const, permissionEndsAt: at(-5) };
    expect(todayNeeds([], ended, NOW)[0]).toMatchObject({ title: 'May the team work again?', why: 'The team stands still. Their permission ended.' });
    expect(todayNeeds([], { ...TEAM, permissionEndsAt: at(-1) }, NOW)[0].why).toBe('The permission ended.');
    expect(todayNeeds([], { ...TEAM, state: 'standing-still', reason: 'permission-paused', permission: undefined, permissionEndsAt: undefined }, NOW))
      .toHaveLength(1);
  });

  it('counts the other open decisions and never says that a held one can wait', () => {
    const items = [item('a', 3), item('b', 2), item('c', 1), item('d'), item('e')];
    expect(otherDecisions(5, todayNeeds(items, TEAM, NOW))).toBe('1 more decision needs you, 2 other decisions can wait');
    expect(otherDecisions(1, [])).toBe('1 other decision can wait');
    expect(otherDecisions(1, todayNeeds([item('a', 1)], TEAM, NOW))).toBeNull();
  });
});

describe('the sentence of the day', () => {
  it('counts what needs the person, or says what is broken', () => {
    expect(headline({ ...CALM, needs: 1 })).toBe('One thing needs you today');
    expect(headline({ ...CALM, needs: 2 })).toBe('Two things need you today');
    expect(headline({ ...CALM, needs: 12 })).toBe('12 things need you today');
    expect(headline({ ...CALM, needs: 2, now: BROKEN })).toBe('An app of Website is not reachable');
  });

  it('says that nothing needs the person only when every source knows it', () => {
    expect(headline(CALM)).toBe('Nothing needs you today');
    expect(headline({ ...CALM, loading: true, incomplete: true })).toBeNull();
    expect(headline({ ...CALM, incomplete: true })).toBe('Not everything could be checked');
    expect(headline({ ...CALM, stale: true })).toBe('Nothing needed you at the last check');
  });

  it('names the rest and the cards finished since the last visit', () => {
    const lead = (facts: Partial<TodayFacts>, before: TodaySeen | null = SEEN, readAt = NOW.getTime()) => leadText({ ...CALM, ...facts }, before, readAt, NOW);
    expect(lead({ needs: 2 })).toBe('Everything else runs. 14 cards were finished since yesterday, 19:00.');
    expect(lead({})).toContain('Everything runs.');
    expect(lead({}, null)).toBe('Everything runs. 5 cards were finished today.');
    // The visit before is older than the days the server names.
    expect(lead({}, { ...SEEN, day: { ...SEEN.day!, date: '2026-12-01' } })).toContain('24 cards were finished in the last 7 days.');
    // A copy from the last visit tells nothing about the time after it.
    expect(lead({}, SEEN, SEEN.at)).toBe('Everything runs.');
    expect(lead({ now: { ...STATE, days: null } })).toContain('not available');
    expect(lead({ now: BROKEN, needs: 2 })).toMatch(/^Two things need you today\./);
    expect(lead({ now: { ...STATE, unavailable: ['health'] } })).toMatch(/^Some checks do not answer\./);
    expect(lead({ stale: true })).not.toContain('Everything');
  });

  it('greets by the time of day and the first name', () => {
    expect(greeting(NOW, 'Alex Example')).toBe('Good morning, Alex');
    expect(greeting(new Date(2026, 11, 28, 15), null)).toBe('Good afternoon');
    expect(greeting(new Date(2026, 11, 28, 2), ' ')).toBe('Good evening');
  });
});

const goal = (key: string, state: string, stepsDone: number) =>
  ({ project: 'P', projectName: 'Demo', key, title: `Goal ${key}`, kind: 'goal' as const, state, steps: 4, stepsDone, next: 'The next test' });
const BRIEF: TeamBrief = {
  team: TEAM, goals: [goal('G1', 'running', 3), goal('G2', 'waiting-for-owner', 1), goal('G3', 'running', 1), goal('G4', 'paused', 1)],
  members: [{ id: 'm1', name: 'Quinn', role: 'Quality lead', department: 'quality', state: 'working' }],
  activity: [{ at: at(-1), member: 'm1', text: 'Found three weak tests.' }, { at: at(-20), member: 'm1', text: 'An old result.' }],
};
const document = (id: string, hours: number, change: Partial<ReadingItem> = {}) =>
  ({ source: 'document', current: true, title: `Doc ${id}`, path: ['P', id], updatedAt: at(hours), ...change }) as ReadingItem;

describe('what has changed', () => {
  it('lists only what came after the last visit, with a link', () => {
    const changes = todayChanges({ now: STATE, team: { ...BRIEF, goals: [goal('G1', 'running', 2), BRIEF.goals[2]] }, documents: [
      document('new', -2), document('old', -30), document('release', -1, { source: 'release' }), document('history', -1, { current: false }),
    ] }, SEEN);
    expect(changes.map(change => [change.text, change.link])).toEqual([
      ['Version 96 is live.', { page: 'now', subPath: [] }], ['New document: Doc new', { page: 'read', subPath: ['P', 'new'] }],
      ['Quinn: Found three weak tests.', { page: 'team', subPath: ['member', 'm1'] }],
    ]);
    expect(changes[2].member).toEqual({ role: 'quality-lead', name: 'Quinn' });
  });

  it('still shows what a source could not tell at the last visit', () => {
    const seen = { ...SEEN, read: { now: SEEN.at, team: SEEN.at - 10 * HOUR, documents: SEEN.at - 20 * HOUR } };
    const sources = { now: { ...STATE, version: null }, team: { ...BRIEF, goals: [] }, documents: [document('old', -30)] };
    expect(todayChanges(sources, seen).map(change => change.text)).toEqual(['New document: Doc old', 'Quinn: Found three weak tests.', 'Quinn: An old result.']);
  });

  it('shows at most three lines, and a goal without an earlier count is no change', () => {
    const quiet = { ...STATE, version: null };
    expect(todayChanges({ now: quiet, team: { ...BRIEF, activity: [] }, documents: [] }, SEEN).map(change => change.text))
      .toEqual(['Goal G1: 3 of 4 steps are finished.']);
    expect(todayChanges({ now: STATE, team: BRIEF, documents: [document('a', -1), document('b', -1)] }, SEEN).map(change => change.text))
      .toEqual(['Version 96 is live.', 'Two new documents are ready.', 'Goal G1: 3 of 4 steps are finished.']);
  });
});

describe('goals, Operations and the age of the page', () => {
  it('counts the running goals that are on track', () => {
    const { rows, heading } = todayGoals(BRIEF);
    expect(heading).toBe('Your goals: 2 of 3 on track');
    expect(rows.map(row => row.state.label)).toEqual(['On track', 'Waits for you', 'On track']);
  });

  it('says that everything runs only when a fresh answer knows it', () => {
    expect(operationsLine(STATE, false)).toMatchObject({ label: 'Everything runs', text: '6 cards are in work. Version 96 is live.', calm: true });
    expect(operationsLine(STATE, true).label).toBe('Everything ran at the last check');
    expect(operationsLine(BROKEN, false)).toMatchObject({ tone: 'danger', label: 'An app of Website is not reachable.' });
    expect(operationsLine({ ...STATE, unavailable: ['health'] }, false).label).toBe('Some checks do not answer');
  });

  it('describes the page by its oldest answer that is not fresh', () => {
    const fresh = { at: 100, fromCopy: false, failed: false };
    expect(joinedState([fresh, { at: null, fromCopy: false, failed: true }])).toEqual(fresh);
    expect(joinedState([{ ...fresh, at: 10 }, { at: 50, fromCopy: false, failed: true }, fresh])).toEqual({ at: 50, fromCopy: false, failed: true });
  });
});
