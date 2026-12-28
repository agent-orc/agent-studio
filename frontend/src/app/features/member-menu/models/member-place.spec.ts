import { describe, expect, it } from 'vitest';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { inRound, memberHref, placeOf, workspaceOf, type MemberInstance } from './member-place';

const project = (id: string, displayName: string, archived = false) => ({ id, displayName, archived });
const WORKSPACES = [
  { id: 'ws-a', isDefault: true, projects: [project('P-0', 'Old', true), project('P-1', 'Harbour'), project('P-2', 'Lagoon')] },
  { id: 'ws-b', isDefault: false, projects: [project('P-3', 'Meadow')] },
] as unknown as RegistryWorkspaceListItem[];
const INSTANCES: MemberInstance[] = [
  { teamMemberId: 'quality-lead', instanceId: 'TMI-4', roleId: 'quality-lead', name: 'Jordan', place: { kind: 'project', id: 'P-2' }, presentation: { portraitUrl: '/p' } },
  { teamMemberId: 'design-lead', instanceId: 'TMI-7', roleId: 'design-lead', name: 'Avery', place: { kind: 'workspace', id: 'ws-a' } },
  { teamMemberId: 'chief-of-staff', instanceId: 'TMI-1', roleId: 'chief-of-staff', name: 'Rowan', place: null },
];
const [first] = WORKSPACES;
const jordan = { id: 'team-member:TMI-4', name: 'Jordan', workspaceId: 'ws-a' };

describe('the place of a member', () => {
  it('finds the workspace by its id, by the project of the page, and else the default one', () => {
    expect(workspaceOf({ ...jordan, workspaceId: 'ws-b' }, WORKSPACES)?.id).toBe('ws-b');
    expect(workspaceOf({ id: 'x', name: 'x', project: 'meadow' }, WORKSPACES)?.id).toBe('ws-b');
    expect(workspaceOf({ id: 'x', name: 'x', project: 'P-3' }, WORKSPACES)?.id).toBe('ws-b');
    expect(workspaceOf({ id: 'x', name: 'x' }, WORKSPACES)?.id).toBe('ws-a');
    expect(workspaceOf({ ...jordan, workspaceId: 'gone' }, WORKSPACES)).toBeNull();
  });

  it('takes the project of the member before the one of the page, and the first active one for a member of the workspace', () => {
    expect(placeOf({ ...jordan, project: 'Harbour' }, first, INSTANCES)).toMatchObject({ id: 'TMI-4', project: { id: 'P-2', name: 'Lagoon' }, teamId: 'P-2', portraitUrl: '/p' });
    expect(placeOf({ id: 'TMI-1', name: 'Rowan', project: 'Lagoon' }, first, INSTANCES)).toMatchObject({ project: { id: 'P-2' }, teamId: 'ws-a' });
    expect(placeOf({ id: 'chief-of-staff', name: 'Rowan' }, first, INSTANCES)).toMatchObject({ id: 'TMI-1', project: { id: 'P-1' } });
    expect(placeOf({ id: 'gone', name: 'Kim' }, first, INSTANCES)).toBeNull();
  });

  it('leads the Owner to the report of the round, and everybody else to the page of the member', () => {
    const place = placeOf(jordan, first, INSTANCES)!;
    expect(memberHref('report', jordan, place, true)).toMatch(/#\/apps\/morning-round\/P-2\/quality-lead$/);
    expect(memberHref('report', jordan, place, false)).toMatch(/#\/workspace\/team\/TMI-4\?workspace=ws-a$/);
    expect(memberHref('team', jordan, null, true), 'without a read').toMatch(/#\/workspace\/team\/TMI-4\?workspace=ws-a$/);
    expect(memberHref('look', jordan, place, true)).toMatch(/#\/apps\/look-and-voice\/P-2\/TMI-4$/);
    const avery = placeOf({ id: 'TMI-7', name: 'Avery' }, first, INSTANCES)!;
    expect(inRound(avery)).toBe(false);
    expect(memberHref('report', { id: 'TMI-7', name: 'Avery' }, avery, true)).toMatch(/#\/workspace\/team\/TMI-7\?workspace=ws-a$/);
    expect(memberHref('look', { id: 'TMI-7', name: 'Avery' }, avery, true)).toMatch(/#\/apps\/look-and-voice\/ws-a\/TMI-7$/);
  });
});
