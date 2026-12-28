import { describe, expect, it } from 'vitest';
import type { RoundBoardMember, RoundWidget } from '../../../report-widgets';
import type { RoundDay, RoundDayMember, RoundRun } from './round-day';
import { ROUND_ROLES } from './round-role';
import type { RoundSeat } from './round-seat';
import type { RoundReport } from './round-team';
import { roundTile, type RoundTileFacts } from './round-tile';

const NOW = new Date(2026, 11, 28, 9, 0);
const ROLE = ROUND_ROLES[3];
const report = (daysAgo: number): RoundReport => ({
  id: 'r', sentence: 'From the report', date: '', publishedAtUtc: new Date(2026, 11, 28 - daysAgo, 7).toISOString(), age: null, status: null,
});
const seat = (latest: RoundReport | null = report(0), staffed = true, portraitUrl: string | null = null): RoundSeat => ({
  role: ROLE,
  figure: { state: 'ready', value: { value: '4', unit: '', note: '2 new', tone: 'danger', rowsTitle: '', rows: [], more: { label: '', route: '' }, facts: {}, readAt: NOW.getTime() } },
  member: { state: 'ready', value: staffed ? { id: 'I1', name: 'Jordan', line: null, portraitUrl, report: { state: 'ready', value: latest } } : null },
});
const day = (change: Partial<RoundDayMember>, date = '2026-12-28'): RoundDay => ({ date, members: [{ roleId: ROLE.id, instanceId: 'I1', state: 'written', ...change }] });
const text = { writtenAtUtc: '2026-12-28T06:00:00Z', say: 'Now {f:bugs} bugs are open', mark: 'proven' as const, sources: [], facts: [{ id: 'bugs', value: '4', form: 'number' }] };
const run = (state: RoundRun['members'][number]['state']): RoundRun => ({ id: 'R', finishedAtUtc: null, members: [{ roleId: ROLE.id, instanceId: 'I1', state }] });
const tile = (facts: Partial<RoundTileFacts>, from = seat()) => roundTile(from, { day: null, run: null, board: null, deadline: null, now: NOW, ...facts });

describe('roundTile', () => {
  it('takes the title of the report, then the sentence with its values, then the report record', () => {
    expect(tile({ day: day({ text: { ...text, report: { title: 'Bugs went up to {f:bugs}' } } }) })).toMatchObject({ headline: 'Bugs went up to 4', line: null });
    expect(tile({ day: day({ text }) }).headline).toBe('Now 4 bugs are open');
    expect(tile({}).headline).toBe('From the report');
  });

  it('dates a text of another day', () => {
    expect(tile({ day: day({ text }, '2026-12-25') }).line?.label).toBe('Report of Friday');
    expect(tile({}, seat(report(1))).line?.label).toBe('Report of Sunday');
    expect(tile({}, seat(report(9))).line?.label).toMatch(/^Report of Saturday,? 19 December$/);
    expect(tile({}, seat(null))).toMatchObject({ headline: null, line: { label: 'No report yet' } });
  });

  it('says why there is no report today, in words', () => {
    expect(tile({ day: day({ state: 'failed', reason: 'The session ended early.' }) }).line?.label).toBe('No report today: The session ended early');
    expect(tile({ day: day({ state: 'failed', reason: 'limit-reached' }) }).line?.label).toBe('No report today: limit reached');
    expect(tile({ day: day({ state: 'failed', reason: 'old' }, '2026-12-25') }).line).toBeNull();
  });

  it('writes only today, and a run comes before the stored state', () => {
    expect(tile({ day: day({ state: 'running' }) }).writing).toBe('writing');
    expect(tile({ day: day({ state: 'running' }, '2026-12-27') }).writing).toBeNull();
    expect(tile({ day: day({ text }), run: run('waiting') }).writing).toBe('waits');
    expect(tile({ day: day({ text }), run: run('running') }).writing).toBe('writing');
    expect(tile({ day: day({ text }), run: run('written') }).writing).toBeNull();
  });

  it('offers the spoken text of its member, but not while the member writes', () => {
    expect(tile({ day: day({ text }) }).instanceId).toBe('I1');
    expect(tile({ day: day({ text }), run: run('running') }).instanceId).toBeNull();
    expect(tile({ day: day({ state: 'not-staffed', instanceId: null }) }).instanceId).toBeNull();
  });

  it('keeps the figure of a role nobody holds', () => {
    for (const absent of [tile({ day: day({ state: 'not-staffed', instanceId: null }) }), tile({}, seat(null, false))]) {
      expect(absent).toMatchObject({ name: 'Quality lead', headline: null, line: { label: 'Not staffed' } });
      expect(absent.widget?.headline).toMatchObject({ value: '4', compare: '2 new', judgement: 'worse' });
    }
  });

  it('shows the picture of the member, and the drawing of the role without one or while nobody holds it', () => {
    const picture = '/api/workspaces/ws/portraits/abc';
    const drawing = 'assets/portraits/quality-lead.svg';
    expect(tile({}, seat(report(0), true, picture)).portrait).toBe(picture);
    expect(tile({}).portrait).toBe(drawing);
    expect(tile({}, seat(null, false)).portrait).toBe(drawing);
    expect(tile({ day: day({ state: 'not-staffed', instanceId: null }) }, seat(report(0), true, picture)).portrait).toBe(drawing);
  });

  it('shows the chosen widget of the board', () => {
    const widgets = [{ id: 'a' }, { id: 'b' }] as RoundWidget[];
    const board = (overview: string) => [{ roleId: ROLE.id, instanceId: 'I1', widgets, overview }] as unknown as RoundBoardMember[];
    expect(tile({ board: board('b') }).widget?.id).toBe('b');
    expect(tile({ board: board('gone') }).widget?.id).toBe('a');
  });
});
