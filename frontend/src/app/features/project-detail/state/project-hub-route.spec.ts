import { describe, expect, it } from 'vitest';
import {
  isDeployStepsQuery,
  isProjectHubRoute,
  parseProjectHubRoute,
  projectHubRoute,
  withProjectHubRoute,
  type ProjectHubRouteProject,
} from './project-hub-route';

const PROJECTS: readonly ProjectHubRouteProject[] = [
  { id: 'PROJ-002', displayName: 'Agent Studio' },
  { id: 'PROJ-017', displayName: 'Runbook' },
];

describe('Project Hub URL contract', () => {
  it.each(['test-quality', 'test-runs'])('keeps test detail on the retired %s rail', section => {
    const target = parseProjectHubRoute('#/projects/PROJ-002/' + section + '?view=tests&test=17&name=loads&filters=a', PROJECTS);
    expect(target?.section).toBe('builds-tests');
    expect(target?.query).toBe('?view=tests&test=17&name=loads');
  });

  it('builds an id-based canonical route with an optional rail', () => {
    expect(projectHubRoute('proj-002', 'overview')).toBe('/projects/PROJ-002');
    expect(projectHubRoute('PROJ-002', 'wiki')).toBe('/projects/PROJ-002/wiki');
  });

  it('resolves immutable project ids and preserves a rail-owned query', () => {
    expect(parseProjectHubRoute(
      '#/projects/PROJ-002/wiki?page=concepts%2Foverview.md&filters=type%3Abug',
      PROJECTS,
    )).toEqual({
      project: PROJECTS[0],
      section: 'wiki',
      legacySlug: false,
      query: '?page=concepts%2Foverview.md',
      workbenchId: null,
    });
  });

  it('accepts the former display-name slug as an input-only alias', () => {
    expect(parseProjectHubRoute('#/projects/agent-studio/settings', PROJECTS)).toEqual({
      project: PROJECTS[0],
      section: 'settings',
      legacySlug: true,
      query: '',
      workbenchId: null,
    });
  });

  it('resolves the first-class Deploy and Operations project routes', () => {
    for (const section of ['deploy', 'operations'] as const) {
      expect(projectHubRoute('PROJ-002', section)).toBe(`/projects/PROJ-002/${section}`);
      expect(parseProjectHubRoute(`#/projects/PROJ-002/${section}`, PROJECTS)?.section)
        .toBe(section);
    }
  });

  it.each(['general', 'repository', 'agents', 'execution', 'review', 'deploy'] as const)('round trips the %s settings topic', topic => {
    const section = `settings/${topic}` as const;
    expect(parseProjectHubRoute('#' + projectHubRoute('PROJ-002', section), PROJECTS)?.section).toBe(section);
  });

  it.each([['settings-defaults', 'settings/agents'], ['settings-overrides', 'settings/review']])('opens the old %s address', (old, topic) => {
    expect(parseProjectHubRoute(`#/projects/PROJ-002/${old}`, PROJECTS)?.section).toBe(topic);
  });

  it('resolves a canonical Dossier detail under the Project Hub', () => {
    expect(parseProjectHubRoute(
      '#/projects/PROJ-002/workbenches/task-detail-usage-panel', PROJECTS,
    )).toEqual({
      project: PROJECTS[0], section: 'workbenches', legacySlug: false,
      query: '', workbenchId: 'task-detail-usage-panel',
    });
  });

  it.each([
    ['deployment', 'deploy', ''],
    ['pipeline', 'deploy', '?view=steps'],
    ['observability', 'operations', ''],
  ])('maps the retired %s section to its new area for a canonical rewrite', (retired, section, query) => {
    expect(parseProjectHubRoute(`#/projects/PROJ-002/${retired}`, PROJECTS)).toEqual({
      project: PROJECTS[0], section, legacySlug: false, query, workbenchId: null, legacySection: true,
    });
  });

  it('keeps the Run steps view as a Deploy query', () => {
    const target = parseProjectHubRoute('#/projects/PROJ-002/deploy?view=steps', PROJECTS);
    expect(target).toEqual({
      project: PROJECTS[0], section: 'deploy', legacySlug: false, query: '?view=steps', workbenchId: null,
    });
    expect(isDeployStepsQuery(target!.query)).toBe(true);
    expect(isDeployStepsQuery('')).toBe(false);
  });

  it('rejects unknown projects, rails, and malformed identifiers', () => {
    expect(parseProjectHubRoute('#/projects/PROJ-999', PROJECTS)).toBeNull();
    expect(parseProjectHubRoute('#/projects/PROJ-002/not-a-rail', PROJECTS)).toBeNull();
    expect(parseProjectHubRoute('#/projects/%E0%A4%A', PROJECTS)).toBeNull();
  });

  it('replaces only the route segment and retains independent hash state', () => {
    expect(withProjectHubRoute(
      '#/workspace/settings&filters=projects%3AAgent%20Studio',
      'PROJ-002',
      'pipeline',
    )).toBe('#/projects/PROJ-002/pipeline&filters=projects%3AAgent%20Studio');
    expect(isProjectHubRoute('#/projects/PROJ-002')).toBe(true);
    expect(isProjectHubRoute('#/workspace/settings')).toBe(false);
  });
});
