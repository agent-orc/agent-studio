import { describe, expect, it } from 'vitest';
import type { RegistryWorkspaceListItem } from '../../../../models/task.model';
import { findRoundProject, roundProjects } from './round-project';

const project = (id: string, displayName: string, archived = false) => ({ id, displayName, shortCode: id.slice(-1), archived });
const workspaces = [
  { id: 'a', displayName: 'A', isDefault: false, projects: [project('P-1', 'Agent Studio'), project('P-2', 'Old', true)] },
  { id: 'b', displayName: 'B', isDefault: true, projects: [project('P-3', 'Website')] },
  { id: 'c', displayName: 'C', isDefault: false, projects: [project('P-4', 'agent studio')] },
] as unknown as RegistryWorkspaceListItem[];

describe('roundProjects', () => {
  it('lists the active projects, those of the chosen and of the default workspace first', () => {
    expect(roundProjects(workspaces, null).map(row => row.id)).toEqual(['P-3', 'P-1', 'P-4']);
    expect(roundProjects(workspaces, 'c').map(row => row.id)).toEqual(['P-4', 'P-3', 'P-1']);
  });

  it('uses the id in the address while two names give the same segment', () => {
    const rows = roundProjects(workspaces, null);
    expect(rows.map(row => row.segment)).toEqual(['website', 'P-1', 'P-4']);
    expect(findRoundProject(rows, 'Website')?.id).toBe('P-3');
    expect(findRoundProject(rows, 'p-4')?.id).toBe('P-4');
    expect(findRoundProject(rows, 'nope')).toBeNull();
  });
});
