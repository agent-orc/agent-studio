import { describe, expect, it } from 'vitest';
import type { StudioTab } from '../../core/navigation/studio-tab';
import type { RegistryProjectSummary } from '../../models/task.model';
import { archivedTabProject } from './studio-shell.archive-state';

const archived = [{ id: 'PROJ-OLD', displayName: 'Old Library', storageLocation: '/srv/old' }] as RegistryProjectSummary[];

describe('archivedTabProject', () => {
  it('finds the archived project of an open task by its key', () => {
    const tab: StudioTab = { kind: 'task', taskKey: 'PROJ-OLD::TLY-1' };
    expect(archivedTabProject(tab, null, null, archived)).toBe('Old Library');
  });

  // AGT-5021: a card answered without its key (a stub) must not fail the shell.
  it('reads a task tab without a key as no archived project', () => {
    const tab = { kind: 'task' } as StudioTab;
    expect(() => archivedTabProject(tab, null, null, archived)).not.toThrow();
    expect(archivedTabProject(tab, null, null, archived)).toBeNull();
  });
});
