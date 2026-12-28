import { describe, expect, it } from 'vitest';
import type { RoundProject } from './round-project';
import { ROUND_ROLES } from './round-role';
import { latestReport, memberOf, nameOf, type RoundInstance, type RoundReportRecord } from './round-team';

const ROLE = ROUND_ROLES.find(role => role.id === 'quality-lead')!;
const PROJECT: RoundProject = { id: 'PROJ-1', name: 'One', shortCode: 'ONE', workspaceId: 'ws', workspaceName: 'W', segment: 'one' };
const NOW = new Date(2026, 11, 28, 9, 0).getTime();
const HOUR = 3_600_000;

function instance(over: Partial<RoundInstance> = {}): RoundInstance {
  return { teamMemberId: 'quality-lead', instanceId: 'I1', roleId: 'quality-lead', name: 'Jordan', handle: 'jordan', state: 'active',
    place: { kind: 'workspace', id: 'ws' }, ...over };
}

function report(id: string, age: number, over: Partial<RoundReportRecord> = {}): RoundReportRecord {
  return { id, teamMemberId: 'quality-lead', instanceId: 'I1', state: 'published', publishedAtUtc: new Date(NOW - age).toISOString(),
    status: 'watch', statusReason: `Says ${id}`, openItems: [], ...over };
}

describe('memberOf', () => {
  const inWorkspace = instance({ instanceId: 'W' });
  const inProject = instance({ instanceId: 'P', place: { kind: 'project', id: 'PROJ-1' } });
  const elsewhere = instance({ instanceId: 'X', place: { kind: 'project', id: 'PROJ-2' } });

  it('takes the instance of the project before the one of the workspace', () => {
    expect(memberOf(ROLE, PROJECT, [inWorkspace, elsewhere, inProject])).toBe(inProject);
    expect(memberOf(ROLE, PROJECT, [elsewhere, inWorkspace])).toBe(inWorkspace);
  });

  it('finds nobody in another project, another role or a member that does not work', () => {
    expect(memberOf(ROLE, PROJECT, [elsewhere, instance({ roleId: 'review-lead' })])).toBeNull();
    expect(memberOf(ROLE, PROJECT, ['paused', 'inactive', 'retired'].map(state => instance({ state })))).toBeNull();
    expect(memberOf(ROLE, PROJECT, [{ ...inProject, state: 'paused' }, inWorkspace])).toBe(inWorkspace);
    expect(memberOf(ROLE, PROJECT, [instance({ state: 'shadow' })])).not.toBeNull();
  });

  it('shows the name Studio has', () => {
    expect(nameOf(instance({ name: 'Kim' }), ROLE)).toBe('Kim');
    expect(nameOf(instance({ name: ' ', displayName: 'Quality' }), ROLE)).toBe('Quality');
    expect(nameOf(instance({ name: null }), ROLE)).toBe('Quality lead');
  });
});

describe('latestReport', () => {
  it('takes the newest completed report of this instance', () => {
    const rows = [report('old', 9 * HOUR), report('new', 2 * HOUR), report('stub', HOUR, { state: 'stub' }), report('other', HOUR, { instanceId: 'I2' })];
    expect(latestReport(instance(), rows, NOW)).toEqual({
      id: 'new', sentence: 'Says new', date: 'Today, 07:00', publishedAtUtc: new Date(NOW - 2 * HOUR).toISOString(), age: null, status: { label: 'Watch', tone: 'warning' },
    });
    expect(latestReport(instance(), [rows[2], rows[3]], NOW)).toBeNull();
  });

  it('falls back to the first open item', () => {
    const row = report('r', HOUR, { statusReason: '  ', openItems: [{ title: 'Test the restore' }, { title: 'Second' }] });
    expect(latestReport(instance(), [row], NOW)?.sentence).toBe('Test the restore');
  });

  it('marks a report as old after one day', () => {
    expect(latestReport(instance(), [report('r', 24 * HOUR)], NOW)).toMatchObject({ date: 'Yesterday, 09:00', age: null });
    expect(latestReport(instance(), [report('r', 25 * HOUR)], NOW)).toMatchObject({ date: 'Yesterday, 08:00', age: '1 day old' });
    const old = latestReport(instance(), [report('r', 6 * 24 * HOUR)], NOW);
    expect(old?.date).toMatch(/^Tuesday,? 22 December$/);
    expect(old?.age).toBe('6 days old');
  });
});
