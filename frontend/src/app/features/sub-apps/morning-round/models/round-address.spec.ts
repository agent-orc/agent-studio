import { describe, expect, it } from 'vitest';
import type { RegistryWorkspaceListItem } from '../../../../models/task.model';
import { ALL, SETUP, parseRoundAddress, roundSubPath } from './round-address';
import { roundProjects } from './round-project';

describe('parseRoundAddress', () => {
  it('reads project and page, and opens the start for an unknown page', () => {
    expect(parseRoundAddress([])).toEqual({ project: null, page: ALL, member: null });
    expect(parseRoundAddress(['first', 'review-lead'])).toEqual({ project: 'first', page: 'review-lead', member: null });
    expect(parseRoundAddress(['first', 'nobody'])).toEqual({ project: 'first', page: ALL, member: null });
  });

  it('reads the setup without a project, and with one from a link', () => {
    expect(parseRoundAddress(['setup'])).toEqual({ project: null, page: SETUP, member: null });
    expect(parseRoundAddress(['setup', 'quality-lead'])).toEqual({ project: null, page: SETUP, member: 'quality-lead' });
    expect(parseRoundAddress(['P-2', 'setup', 'quality-lead'])).toEqual({ project: 'P-2', page: SETUP, member: 'quality-lead' });
    expect(parseRoundAddress(['setup', 'nobody']).member).toBeNull();
  });

  it('completes the address of every page', () => {
    expect(roundSubPath('first', ALL)).toEqual(['first', 'all']);
    expect(roundSubPath('first', SETUP)).toEqual(['setup']);
    expect(roundSubPath('first', SETUP, 'quality-lead')).toEqual(['setup', 'quality-lead']);
  });

  it('keeps a project called Setup reachable by its id', () => {
    const workspaces = [{ id: 'w', displayName: 'W', isDefault: true, projects: [{ id: 'P-9', displayName: 'Setup', shortCode: 'S', archived: false }] }];
    expect(roundProjects(workspaces as unknown as RegistryWorkspaceListItem[], null)[0].segment).toBe('P-9');
  });
});
