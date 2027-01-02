import { describe, expect, it } from 'vitest';
import {
  bugsFigure, deploysFigure, environmentsFigure, questionsFigure, quotaFigure, reviewFigure, studioPageOf,
  type BugsAnswer, type CycleTimeAnswer, type OperationsAnswer, type QuotaAnswer,
} from './round-figures';
import type { DecideItem } from '../../../decide';
import type { RoundProject } from './round-project';

const PROJECT: RoundProject = { id: 'PROJ-1', name: 'One', shortCode: 'ONE', workspaceId: 'ws', workspaceName: 'W', segment: 'one' };
const NOW = new Date(2026, 11, 28, 9, 0).getTime();
const HOUR = 3_600_000;
const ago = (hours: number) => new Date(NOW - hours * HOUR).toISOString();

describe('questionsFigure', () => {
  const item = (key: string, hours: number, over: Partial<DecideItem> = {}): DecideItem => ({
    occurrenceId: key, subjectKind: 'card', subjectKey: key, cardKey: key, group: 'questions', title: key, shortText: '', waitingSince: ago(hours), project: 'PROJ-1', ...over,
  });

  it('counts the questions of this project and of the whole workspace, the oldest first', () => {
    const figure = questionsFigure([
      item('A', 2), item('B', 50), item('C', 90, { project: 'PROJ-2' }), item('D', 90, { group: 'stuck' }),
      item('E', 1, { subjectKind: 'record', subjectKey: 'DEC-7', cardKey: undefined }),
      item('operator-approval.pending|F', 3, { subjectKind: 'attention', cardKey: undefined, project: undefined }),
    ], 0, PROJECT, NOW);
    expect(figure).toMatchObject({ value: '4', unit: 'questions', note: 'oldest 2 days', tone: 'warning', facts: { 'questions.open': '3' } });
    expect(figure.rows.map(row => row.route)).toEqual(['/tasks/B', '/decisions', '/tasks/A', '/decisions/DEC-7']);
  });

  it('names the member that asks and opens its page', () => {
    const member = { workspaceId: 'ws', instanceId: 'TMI-2', roleId: 'release-manager', name: 'Casey', role: 'Release manager' };
    const [row] = questionsFigure([item('G', 1, { subjectKind: 'team-member-item', cardKey: undefined, member })], 0, PROJECT, NOW).rows;
    expect(row).toMatchObject({ label: 'Casey', route: '/workspace/team/TMI-2?workspace=ws' });
  });

  it('says when nothing waits and when the server could not read a source', () => {
    expect(questionsFigure([], 0, PROJECT, NOW)).toMatchObject({ value: '0', note: 'nothing waits', tone: 'plain' });
    expect(questionsFigure([item('A', 1)], 1, PROJECT, NOW)).toMatchObject({ value: '1', unit: 'question', note: '1 source could not be read', tone: 'warning' });
  });
});

describe('deploysFigure', () => {
  const run = (id: string, hours: number) => ({ id, environmentId: 'staging', trigger: 'deploy', createdAtUtc: ago(hours), finishedAtUtc: ago(hours) });

  it('adds both totals and lists the newest runs first', () => {
    const figure = deploysFigure({ items: [run('a', 1), run('b', 9)], total: 12 }, { items: [run('c', 5)], total: 1 }, PROJECT, NOW);
    expect(figure).toMatchObject({ value: '13', note: '1 failed', facts: { 'deploys.week': '13', 'deploys.week-failed': '1' } });
    expect(figure.rows.map(row => [row.id, row.state?.label])).toEqual([['a', 'Succeeded'], ['c', 'Failed'], ['b', 'Succeeded']]);
    expect(deploysFigure({ items: [], total: 0 }, { items: [], total: 0 }, PROJECT, NOW)).toMatchObject({ value: '0', note: 'no deploy finished' });
  });
});

describe('environmentsFigure', () => {
  const row = (name: string, state: string | null, incident: { kind: string; endedAt?: string } | null = null): OperationsAnswer['environments'][number] =>
    ({ environment: { id: name, name }, observed: state ? { state } : null, runtimeIncident: incident });
  const figure = (...environments: OperationsAnswer['environments'][number][]) => environmentsFigure({ environments }, PROJECT);

  it('counts the running ones and names the first problem', () => {
    expect(figure(row('Live', 'running'), row('Demo', 'stopped'))).toMatchObject({ value: '1 of 2', note: 'Demo: stopped', tone: 'danger' });
    expect(figure(row('Live', 'running'))).toMatchObject({ value: '1 of 1', note: 'all running', tone: 'plain' });
    expect(figure(row('Live', 'running', { kind: 'crash-loop' }))).toMatchObject({ value: '0 of 1', note: 'Live: crash loop' });
    expect(figure(row('Live', 'running', { kind: 'crash-loop', endedAt: ago(1) }))).toMatchObject({ value: '1 of 1' });
  });

  it('does not call an environment down that nobody observed', () => {
    expect(figure(row('Live', null), row('Demo', null))).toMatchObject({ value: 'Not observed', note: '2 environments', tone: 'plain' });
    expect(figure(row('Live', null)).facts, 'nobody observed one').not.toHaveProperty(['environments.running']);
    expect(figure(row('Live', 'running'), row('Demo', null)).facts).toEqual({ 'environments.total': '2', 'environments.not-observed': '1', 'environments.running': '1' });
    expect(figure(row('Live', 'running'), row('Demo', null))).toMatchObject({ value: '1 of 2', note: '1 not observed', tone: 'plain' });
    expect(figure()).toMatchObject({ value: '0', note: 'no environment declared' });
  });
});

describe('bugsFigure', () => {
  const day = (count: number, references: string[], opened: string[] = []): BugsAnswer['days'][number] =>
    ({ openBugCards: { count, references }, bugCardsOpened: { references: opened } });

  it('compares with a week ago and lists new bugs first', () => {
    const figure = bugsFigure({ days: [day(1, ['A']), day(2, ['A', 'B'], ['B'])] }, PROJECT);
    expect(figure).toMatchObject({ value: '2', note: '1 more than a week ago', tone: 'danger' });
    expect(figure.rows.map(row => row.id)).toEqual(['B', 'A']);
    expect(bugsFigure({ days: [day(3, []), day(1, [])] }, PROJECT)).toMatchObject({ note: '2 fewer than a week ago', tone: 'plain' });
    expect(bugsFigure({ days: [day(1, []), day(1, [])] }, PROJECT).note).toBe('as many as a week ago');
  });
});

describe('reviewFigure', () => {
  const answer = (p50: number | null, stage = 'reviewWait'): CycleTimeAnswer => ({
    aggregates: [{ stage: 'coding', count: 9, p50: 60 }, { stage, count: 3, p50 }],
    tasks: [{ taskKey: 'A', title: 'a', stages: { reviewWait: 600 } }, { taskKey: 'B', title: 'b', stages: { reviewWait: 7200 } }, { taskKey: 'C', title: 'c', stages: null }],
  });

  it('shows the median of the review stage, which the server gives in seconds', () => {
    const figure = reviewFigure(answer(25_560), PROJECT);
    expect(figure).toMatchObject({ value: '7.1', unit: 'h', note: 'median of 3 cards, 7 days', facts: { 'review.cards': '3', 'review.median': '7.1 h' } });
    expect(reviewFigure(answer(90 * 3600), PROJECT).facts['review.median'], 'as the server writes it').toBe('3.8 d');
    expect(figure.rows.map(row => [row.id, row.meta])).toEqual([['B', '2 h'], ['A', '10 min']]);
    expect(reviewFigure(answer(null), PROJECT)).toMatchObject({ value: 'None', unit: '' });
  });

  it('fails when the server names the stage otherwise', () => {
    expect(() => reviewFigure(answer(1, 'review'), PROJECT)).toThrow(/reviewWait/);
  });
});

describe('quotaFigure', () => {
  const cli = (cliId: string, usedPct: number | null, over: Partial<QuotaAnswer['clis'][number]> = {}): QuotaAnswer['clis'][number] => ({
    cliId, fetchedAt: ago(0), ttlSeconds: 600, suspicious: false, probeFailedAt: null,
    windows: [{ label: 'Current week (all models)', usedPct, resetAtUtc: new Date(2026, 11, 31, 9, 0).toISOString(), suspiciousReason: null }],
    ...over,
  });

  it('shows the subscription that is used most', () => {
    const figure = quotaFigure({ clis: [cli('claude', 40.4), cli('codex', 91)] }, NOW);
    expect(figure).toMatchObject({ value: '91', unit: '%', tone: 'warning' });
    expect(figure.note).toMatch(/, resets Thursday 09:00$/);
    expect(figure.rows).toHaveLength(2);
    expect(quotaFigure({ clis: [cli('claude', 40.4)] }, NOW)).toMatchObject({ value: '40', note: 'resets Thursday 09:00', tone: 'plain' });
  });

  it('takes the week over all models, not the session or the week of one model', () => {
    const window = (label: string, usedPct: number) => ({ label, usedPct, resetAtUtc: null, suspiciousReason: null });
    const value = (...windows: ReturnType<typeof window>[]) => quotaFigure({ clis: [cli('claude', 0, { windows })] }, NOW).value;
    expect(value(window('Current session (5h)', 90), window('Current week (Fable)', 70), window('Current week (all models)', 20))).toBe('20');
    expect(value(window('Current week (Fable)', 70), window('Weekly', 30))).toBe('30');
  });

  it('dates an old reading and fails without any', () => {
    expect(quotaFigure({ clis: [cli('claude', 40, { fetchedAt: ago(3) })] }, NOW).note).toBe('as of today, 06:00');
    expect(() => quotaFigure({ clis: [cli('claude', null), cli('codex', 5, { suspicious: true })] }, NOW)).toThrow(/weekly quota/);
  });
});

it('leads from each figure to its Studio page', () => {
  expect(studioPageOf('bugs', PROJECT)).toEqual({ label: 'Open the board', route: '/projects/PROJ-1/board' });
  expect(studioPageOf('quota', PROJECT).route).toBe('/development/usage');
});
