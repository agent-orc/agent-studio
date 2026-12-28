import { describe, expect, it } from 'vitest';
import { barOf, durationText, reasonText, reportsText, runOfToday, scaleOf, tokenBudget, tokenText, writes, type RoundRun, type RoundRunMember } from './round-run';

const BASE = new Date(2026, 11, 28, 7, 0).getTime();
const at = (minutes: number) => new Date(BASE + minutes * 60_000).toISOString();
const NOW = new Date(BASE + 180 * 60_000);

function member(instanceId: string, from: number | null, to: number | null, changes: Partial<RoundRunMember> = {}): RoundRunMember {
  return { instanceId, roleId: instanceId, state: 'written', startedAtUtc: from === null ? null : at(from), finishedAtUtc: to === null ? null : at(to), tokens: 14_000, skills: [], ...changes };
}
function run(id: string, start: number, members: RoundRunMember[], open = false): RoundRun {
  return { id, startedAtUtc: at(start), finishedAtUtc: open ? null : at(start + 30), startedBy: { kind: 'schedule', name: 'schedule' }, tokens: 0, members };
}

describe('the run of today', () => {
  const daily = run('daily', 0, [member('chief', 20, 24), member('quality', 0, 11), member('host', null, 5, { state: 'failed', reason: 'No host was free.' })]);

  it('keeps all members when one writes again, newest entry first', () => {
    const first = run('one', 60, [member('quality', 60, 65)]);
    const second = run('two', 90, [member('quality', 90, null, { state: 'running' })], true);
    const today = runOfToday([second, first, daily, run('old', -1440, [])], NOW)!;
    expect(today.run.id).toBe('daily');
    expect(today.entries.map(entry => entry.member.instanceId)).toEqual(['quality', 'chief', 'host']);
    expect(today.entries[0].again?.startedAtUtc).toBe(at(90));
    expect(today.entries.map(writes)).toEqual([true, false, false]);
  });

  it('is the newest of two complete runs, also shows a member of a later run only, and is null on another day', () => {
    const noon = run('noon', 120, [member('chief', 121, 125), member('quality', 120, 124), member('host', 120, 126)]);
    expect(runOfToday([daily, noon], NOW)!.run.id).toBe('noon');
    expect(runOfToday([daily, noon], NOW)!.entries.every(entry => entry.again === null)).toBe(true);
    expect(runOfToday([run('late', 100, [member('new', 100, 104)]), daily], NOW)!.entries).toHaveLength(4);
    expect(runOfToday([run('old', -1440, [member('chief', -1440, -1430)])], NOW)).toBeNull();
    expect(runOfToday([], NOW)).toBeNull();
  });

  it('draws every bar inside the axis', () => {
    const scale = scaleOf(daily, NOW.getTime());
    expect(scale.minutes).toBe(24);
    expect(scale.ticks.map(tick => tick.label)).toEqual(['07:00', '07:10', '07:20']);
    const bar = barOf(daily.members[0], scale, NOW.getTime())!;
    expect(bar.start + bar.width).toBeCloseTo(100);
    expect(barOf(daily.members[2], scale, NOW.getTime())).toBeNull();
    expect(barOf(member('later', 100, 104), scale, NOW.getTime())).toBeNull();
    const long = scaleOf(run('long', 0, [member('chief', 0, null, { state: 'running' })], true), NOW.getTime());
    expect(long.minutes).toBe(180);
    expect(long.ticks.length).toBeLessThan(6);
  });

  it('puts times, tokens and failures into words', () => {
    expect([durationText(at(0), at(24)), durationText(at(0), at(65)), durationText(at(0), at(0)), durationText(at(0), null)]).toEqual(['24 min', '1 h 5 min', 'under 1 min', null]);
    expect([tokenText(0), tokenText(999), tokenText(81_400), tokenText(1_250_000)]).toEqual(['0', '999', '81k', '1,250k']);
    expect(reportsText(daily)).toBe('2 of 3');
    expect(reasonText(daily.members[2])).toBe('No host was free.');
    expect(reasonText(member('x', 0, 1, { reason: 'model-call-failed' }))).toBe('The report could not be written (model-call-failed).');
    expect(reasonText(member('x', 0, 1))).toBe('No reason was recorded.');
  });

  it('measures the day against its limit', () => {
    expect(tokenBudget(50_000, 200_000)).toEqual({ percent: 25, over: false, words: '150k left for another run' });
    expect(tokenBudget(230_000, 200_000)).toEqual({ percent: 100, over: true, words: '30k above the limit' });
    expect(tokenBudget(0, 0).percent).toBe(0);
  });
});
