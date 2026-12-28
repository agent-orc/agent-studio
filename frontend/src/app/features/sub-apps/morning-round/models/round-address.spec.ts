import { describe, expect, it } from 'vitest';
import type { RegistryWorkspaceListItem } from '../../../../models/task.model';
import { ALL, MINUTES, SETUP, parseRoundAddress, roundSubPath } from './round-address';
import { findRoundProject, roundProjects } from './round-project';

/** The names of the projects a test knows. */
const known = (...names: string[]) => (segment: string) => names.includes(segment);

describe('parseRoundAddress', () => {
  it('reads project and page, and opens the start for an unknown page', () => {
    expect(parseRoundAddress([], known())).toEqual({ project: null, page: ALL, member: null });
    expect(parseRoundAddress(['first'], known('first'))).toEqual({ project: 'first', page: ALL, member: null });
    expect(parseRoundAddress(['first', 'review-lead'], known('first'))).toEqual({ project: 'first', page: 'review-lead', member: null });
    expect(parseRoundAddress(['first', 'nobody'], known('first'))).toEqual({ project: 'first', page: ALL, member: null });
    expect(parseRoundAddress(['nope'], known('first'))).toEqual({ project: 'nope', page: ALL, member: null });
  });

  it('reads a page without a project, and the one of a project with that name', () => {
    for (const page of ['quality-lead', ALL, MINUTES, SETUP]) {
      expect(parseRoundAddress([page], known('first'))).toEqual({ project: null, page, member: null });
      expect(parseRoundAddress([page], known(page))).toEqual({ project: page, page: ALL, member: null });
      expect(parseRoundAddress([page, MINUTES], known(page))).toEqual({ project: page, page: MINUTES, member: null });
    }
    expect(parseRoundAddress(['quality-lead', MINUTES], known('first')).project).toBe('quality-lead');
  });

  it('reads the setup without a project, and with one from a link', () => {
    expect(parseRoundAddress(['setup', 'quality-lead'], known())).toEqual({ project: null, page: SETUP, member: 'quality-lead' });
    expect(parseRoundAddress(['P-2', 'setup', 'quality-lead'], known('P-2'))).toEqual({ project: 'P-2', page: SETUP, member: 'quality-lead' });
    expect(parseRoundAddress(['setup', 'nobody'], known()).member).toBeNull();
  });

  it('completes the address of every page', () => {
    expect(roundSubPath('first', ALL, null, false)).toEqual(['first', 'all']);
    expect(roundSubPath('first', SETUP, null, false)).toEqual(['setup']);
    expect(roundSubPath('first', SETUP, 'quality-lead', false)).toEqual(['setup', 'quality-lead']);
  });

  it('keeps the setup of every project reachable beside a project called Setup', () => {
    const workspaces = [{ id: 'w', displayName: 'W', isDefault: true, projects: [{ id: 'P-9', displayName: 'Setup', shortCode: 'S', archived: false }] }];
    const projects = roundProjects(workspaces as unknown as RegistryWorkspaceListItem[], null);
    expect(projects[0].segment).toBe('P-9');
    const address = roundSubPath('P-9', SETUP, 'quality-lead', true);
    expect(parseRoundAddress(address, segment => findRoundProject(projects, segment) !== null)).toEqual({ project: 'P-9', page: SETUP, member: 'quality-lead' });
  });
});
