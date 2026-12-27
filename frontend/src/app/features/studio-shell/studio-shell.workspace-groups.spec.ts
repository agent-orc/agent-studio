import { describe, expect, it } from 'vitest';
import type { RegistryProjectSummary, RegistryWorkspaceListItem } from '../../models/task.model';
import { buildExplorerWorkspaceGroups, type ExplorerProjectRow } from './studio-shell.workspace-groups';

function project(displayName: string, workspaceId: string, storage: string): RegistryProjectSummary {
  return {
    sourceType: 'local-folder',
    id: `PROJ-${displayName}`,
    displayName,
    shortCode: displayName.slice(0, 3).toUpperCase(),
    workspaceId,
    color: null,
    cliDefault: null,
    modelDefault: null,
    sortOrder: 0,
    storageLocation: storage,
    repositoryPath: null,
    rootPath: null,
    repositoryUrl: null,
    urls: [],
    archived: false,
    createdAt: '2026-01-01T00:00:00Z',
  };
}

function workspace(
  id: string,
  displayName: string,
  sortOrder: number,
  projects: RegistryProjectSummary[],
): RegistryWorkspaceListItem {
  return { id, displayName, sortOrder, isDefault: id === 'ws-default', color: null, createdAt: '2026-01-01T00:00:00Z', projects };
}

function row(name: string): ExplorerProjectRow {
  return { name, initial: name[0]?.toUpperCase() ?? '?', color: '#888', totalJobs: 0, isActive: false };
}

const noStorage = new Map<string, string>();

describe('buildExplorerWorkspaceGroups (header project picker)', () => {
  it('lists a newly registered project before watch paths refresh', () => {
    const groups = buildExplorerWorkspaceGroups(
      [],
      [workspace('ws-default', 'Default', 0, [project('New project', 'ws-default', '/store/PROJ-2/tasks')])],
      [], noStorage, 'New project');
    expect(groups[0].projects.map(p => p.name)).toEqual(['New project']);
    expect(groups[0].projects[0].isActive).toBe(true);
  });

  it('groups project rows under their registry workspace by display name', () => {
    const groups = buildExplorerWorkspaceGroups([row('Alpha'), row('Beta')], [
      workspace('ws-default', 'Default', 0, [project('Alpha', 'ws-default', '/repos/Alpha')]),
      workspace('ws-2', 'Side Projects', 1, [project('Beta', 'ws-2', '/repos/Beta')]),
    ], [], noStorage);
    expect(groups.map(g => g.displayName)).toEqual(['Default', 'Side Projects']);
    expect(groups[0].projects.map(p => p.name)).toEqual(['Alpha']);
    expect(groups[1].projects.map(p => p.name)).toEqual(['Beta']);
  });

  it('matches a renamed workspace project by its storage-folder tail', () => {
    const groups = buildExplorerWorkspaceGroups([row('Gamma')], [
      workspace('ws-default', 'Default', 0, [project('Renamed', 'ws-default', 'C:/repos/Gamma')]),
    ], [], noStorage);
    expect(groups).toHaveLength(1);
    expect(groups[0].projects.map(p => p.name)).toEqual(['Gamma']);
  });

  it('puts rows with no registry match into an Unassigned group', () => {
    const groups = buildExplorerWorkspaceGroups([row('Alpha'), row('Orphan')], [
      workspace('ws-default', 'Default', 0, [project('Alpha', 'ws-default', '/repos/Alpha')]),
    ], [], noStorage);
    expect(groups.map(g => g.id)).toEqual(['ws-default', '__unassigned__']);
    expect(groups[1].projects.map(p => p.name)).toEqual(['Orphan']);
  });

  it('keeps a registered project with no valid workspace in Unassigned with its id', () => {
    const orphan = project('AI Patterns', '', '/repos/AI Patterns');
    const groups = buildExplorerWorkspaceGroups([row('AI Patterns')],
      [workspace('ws-default', 'Default', 0, [])], [orphan], noStorage);
    expect(groups.find(group => group.id === '__unassigned__')?.projects[0]).toMatchObject({
      name: 'AI Patterns',
      projectId: orphan.id,
      workspaceId: null,
    });
  });

  it('falls back to a single legacy folder when the registry is empty', () => {
    const groups = buildExplorerWorkspaceGroups([row('Alpha'), row('Beta')], [], [], noStorage);
    expect(groups).toHaveLength(1);
    expect(groups[0].id).toBe('__all__');
    expect(groups[0].projects.map(p => p.name)).toEqual(['Alpha', 'Beta']);
  });
});
