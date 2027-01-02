import { afterEach, describe, expect, it, vi } from 'vitest';
import type { StudioTab } from './studio-tab';
import {
  goalHref,
  magazineHref,
  parseStudioRoute,
  navigateStudioRoute,
  replaceStudioRouteQuery,
  replaceTaskPaneRoute,
  studioRouteForTab,
  teamHref,
} from './studio-route';

describe('team member team routes', () => {
  it('parses team and team member routes', () => {
    expect(parseStudioRoute('#/workspace/team')).toEqual({ kind: 'team', teamMemberId: null });
    expect(parseStudioRoute('#/workspace/team/prs_one')).toEqual({ kind: 'team', teamMemberId: 'prs_one' });
    expect(studioRouteForTab({ kind: 'team', teamMemberId: 'prs_one' })).toBe('/workspace/team/prs_one');
    expect(parseStudioRoute('#/workspace/team/roles')).toEqual({ kind: 'team', teamMemberId: 'roles' });
  });

  it('keeps the People and Manage tabs of the Team page in the address', () => {
    const tab = { kind: 'team', teamMemberId: null, tab: 'manage', workspaceId: 'ws-one' } as const;
    expect(teamHref(tab)).toBe('#/workspace/team?tab=manage&workspace=ws-one');
    expect(parseStudioRoute(teamHref(tab))).toEqual(tab);
    expect(parseStudioRoute('#/workspace/team?tab=manage')).toEqual({ kind: 'team', teamMemberId: null, tab: 'manage' });
    expect(parseStudioRoute('#/workspace/team?tab=people')).toEqual({ kind: 'team', teamMemberId: null, tab: 'people' });
    expect(parseStudioRoute('#/workspace/team?tab=work')).toEqual({ kind: 'team', teamMemberId: null });
    expect(parseStudioRoute('#/workspace/team/prs_one?tab=manage')).toEqual({ kind: 'team', teamMemberId: 'prs_one' });
  });

  it('round-trips a member Memory link', () => {
    const tab = { kind: 'team', teamMemberId: 'member-1', workspaceId: 'ws-one', memberSection: 'notes' } as const;
    const href = teamHref(tab);
    expect(href).toBe('#/workspace/team/member-1?workspace=ws-one&section=notes');
    expect(parseStudioRoute(href)).toEqual(tab);
  });

  it('round-trips a focused Goal and accepts the existing Goals page link', () => {
    const tab = { kind: 'team', teamMemberId: 'goals:PROJ-002', goalKey: 'AGT-G1', workspaceId: 'ws-one' } as const;
    const path = '/workspace/team/goals%3APROJ-002';
    const focused = `${path}?workspace=ws-one&focus=AGT-G1`;
    expect(studioRouteForTab(tab)).toBe(focused);
    expect(parseStudioRoute(`#${focused}`)).toEqual(tab);
    expect(parseStudioRoute(`#${path}`)).toEqual({ kind: 'team', teamMemberId: 'goals:PROJ-002' });
    expect(parseStudioRoute(`#${path}?focus=%20`)).toEqual(parseStudioRoute(`#${path}`));
  });

  it('round-trips the page of one goal (AGT-5288)', () => {
    const tab = { kind: 'goal', projectName: 'Demo Project', goalKey: 'AGT-G1' } as const;
    expect(studioRouteForTab(tab)).toBe('/goals/Demo%20Project/AGT-G1');
    expect(goalHref(tab)).toBe('#/goals/Demo%20Project/AGT-G1');
    expect(parseStudioRoute(goalHref(tab))).toEqual(tab);
    expect(parseStudioRoute('#/goals/PROJ-002')).toBeNull();
    expect(parseStudioRoute('#/goals/PROJ-002/AGT-G1/extra')).toBeNull();
  });

  it('round-trips the skill a card opens in the Skill library', () => {
    const tab = { kind: 'team', teamMemberId: 'skills', skillId: 'studio/angular' } as const;
    const href = teamHref(tab);
    expect(href).toBe('#/workspace/team/skills?skill=studio%2Fangular');
    expect(parseStudioRoute(href)).toEqual(tab);
    expect(parseStudioRoute('#/workspace/team/member-1?skill=studio%2Fangular'))
      .toEqual({ kind: 'team', teamMemberId: 'member-1' });
  });
});
describe('Studio route contract', () => {
  afterEach(() => {
    vi.restoreAllMocks();
    history.replaceState(null, '', '/');
  });

  it('round-trips the Style system route', () => {
    const tab = { kind: 'welcome', page: 'style-system' } as const;
    expect(studioRouteForTab(tab)).toBe('/style-system');
    expect(parseStudioRoute('#/style-system')).toEqual(tab);
  });

  it('round-trips the workspace-wide Insights and Wiki routes (AGT-5116)', () => {
    for (const page of ['insights', 'wiki'] as const) {
      const tab = { kind: 'welcome', page } as const;
      expect(studioRouteForTab(tab)).toBe(`/${page}`);
      expect(parseStudioRoute(`#/${page}`)).toEqual(tab);
    }
  });

  it('round-trips the workspace-wide Goals route (AGT-5116)', () => {
    expect(studioRouteForTab({ kind: 'team', teamMemberId: 'goals' })).toBe('/workspace/team/goals');
    expect(parseStudioRoute('#/workspace/team/goals')).toEqual({ kind: 'team', teamMemberId: 'goals' });
  });

  it('round-trips the Decision Desk while keeping the board filter segment', () => {
    history.replaceState(null, '', '/#/board&filters=type%3Abug');
    const route = studioRouteForTab({ kind: 'decision-desk' });
    expect(route).toBe('/decision-desk');
    navigateStudioRoute(route!);
    expect(location.hash).toBe('#/decision-desk&filters=type%3Abug');
    expect(parseStudioRoute(location.hash)).toEqual({ kind: 'decision-desk' });
  });

  it('opens Progress & Story at #/progress and names the project in #/progress/<project> (AGT-5026)', () => {
    expect(parseStudioRoute('#/progress')).toEqual({ kind: 'progress' });
    expect(parseStudioRoute('#/progress/demo-app')).toEqual({ kind: 'progress', projectSlug: 'demo-app' });
    expect(parseStudioRoute('#/progress/demo-app/extra')).toBeNull();
    expect(studioRouteForTab({ kind: 'welcome', page: 'progress' })).toBe('/progress');
    expect(studioRouteForTab({ kind: 'welcome', page: 'progress', projectName: 'Demo App' })).toBe('/progress/demo-app');
    // A project hub section of the same name stays a hub route.
    expect(parseStudioRoute('#/projects/demo-app/progress')).toMatchObject({ kind: 'hub', section: 'progress' });
  });

  it('opens the Journal at #/journal and names the project in #/journal/<project> (AGT-5599)', () => {
    expect(parseStudioRoute('#/journal')).toEqual({ kind: 'journal' });
    expect(parseStudioRoute('#/journal/demo-app')).toEqual({ kind: 'journal', projectSlug: 'demo-app' });
    expect(parseStudioRoute('#/journal/demo-app/extra')).toBeNull();
    expect(studioRouteForTab({ kind: 'welcome', page: 'journal' })).toBe('/journal');
    expect(studioRouteForTab({ kind: 'welcome', page: 'journal', projectName: 'Demo App' })).toBe('/journal/demo-app');
  });

  it('opens the Benchmark board at #/benchmark (AGT-5182)', () => {
    expect(parseStudioRoute('#/benchmark')).toEqual({ kind: 'welcome', page: 'benchmark' });
    expect(parseStudioRoute('#/benchmark/extra')).toBeNull();
    expect(studioRouteForTab({ kind: 'welcome', page: 'benchmark' })).toBe('/benchmark');
  });

  it('reads #/workspaces and writes it back unchanged (AGT-5561)', () => {
    const route = parseStudioRoute('#/workspaces');
    expect(route).toEqual({ kind: 'welcome', page: 'workspaces' });
    expect(studioRouteForTab(route as StudioTab)).toBe('/workspaces');
    expect(parseStudioRoute('#/workspaces/extra')).toBeNull();
  });

  it('gives every Decisions tab its own hash route and keeps the old routes (AGT-5020)', () => {
    const tabs = [
      [{ kind: 'decision-desk', view: 'needs' }, '/decisions'],
      [{ kind: 'decision-desk', view: 'log' }, '/decisions/log'],
      [{ kind: 'decision-desk', view: 'changes' }, '/decisions/changes'],
      [{ kind: 'decision-desk', view: 'activity' }, '/decisions/activity'],
    ] as const;
    for (const [tab, route] of tabs) {
      expect(studioRouteForTab(tab)).toBe(route);
      expect(parseStudioRoute(`#${route}`)).toEqual(tab);
    }
    expect(parseStudioRoute('#/decision-desk')).toEqual({ kind: 'decision-desk' });
    expect(parseStudioRoute('#/decisions/DEC-AGT-12')).toEqual({ kind: 'decision-record', id: 'DEC-AGT-12' });
    expect(parseStudioRoute('#/decisions/dec-agt-12')).toEqual({ kind: 'decision-record', id: 'DEC-AGT-12' });
    expect(parseStudioRoute('#/decisions/unknown')).toBeNull();
  });

  it('gives every Run page tab its own hash route; the area route names its first tab (AGT-5023)', () => {
    const tabs = [
      [{ kind: 'welcome', page: 'development', view: 'security' }, '/development/security'],
      [{ kind: 'welcome', page: 'development', view: 'overview' }, '/development'],
      [{ kind: 'welcome', page: 'development', view: 'completed' }, '/development/completed'],
      [{ kind: 'welcome', page: 'development', view: 'hosts' }, '/development/hosts'],
      [{ kind: 'welcome', page: 'development', view: 'usage' }, '/development/usage'],
      [{ kind: 'welcome', page: 'delivery', view: 'runbooks' }, '/delivery/runbooks'],
      [{ kind: 'welcome', page: 'delivery', view: 'environments' }, '/delivery'],
      [{ kind: 'welcome', page: 'delivery', view: 'flow' }, '/delivery/flow'],
      [{ kind: 'welcome', page: 'delivery', view: 'history' }, '/delivery/history'],
      [{ kind: 'welcome', page: 'delivery', view: 'studio-version' }, '/delivery/studio-version'],
      [{ kind: 'welcome', page: 'operations', view: 'infrastructure' }, '/operations/infrastructure'],
      [{ kind: 'welcome', page: 'operations', view: 'security' }, '/operations/security'],
      [{ kind: 'welcome', page: 'operations', view: 'incidents' }, '/operations/incidents'],
      [{ kind: 'welcome', page: 'operations', view: 'recovery' }, '/operations/recovery'],
      [{ kind: 'welcome', page: 'operations', view: 'distribution' }, '/operations/distribution'],
      [{ kind: 'welcome', page: 'operations', view: 'overview' }, '/operations'],
      [{ kind: 'welcome', page: 'operations', view: 'monitoring' }, '/operations/monitoring'],
      [{ kind: 'welcome', page: 'operations', view: 'backups' }, '/operations/backups'],
    ] as const;
    for (const [tab, route] of tabs) {
      expect(studioRouteForTab(tab)).toBe(route);
      expect(parseStudioRoute(`#${route}`)).toEqual(tab);
    }
    expect(parseStudioRoute('#/delivery/environments')).toEqual({ kind: 'welcome', page: 'delivery', view: 'environments' });
    expect(parseStudioRoute('#/operations/unknown')).toBeNull();
    expect(parseStudioRoute('#/development/hosts/extra')).toBeNull();
    // The old deploy and operations routes keep their views.
    expect(parseStudioRoute('#/workspace/deployments')).toEqual({ kind: 'deployment-dashboard' });
    expect(parseStudioRoute('#/workspace/operations/structure')).toEqual({ kind: 'structure' });
    expect(parseStudioRoute('#/projects/demo-app/operations')).toMatchObject({ kind: 'hub', section: 'operations' });
    expect(parseStudioRoute('#/projects/demo-app/deploy')).toMatchObject({ kind: 'hub', section: 'deploy' });
  });

  it('shares graph focus and filters through a stable project ID', () => {
    history.replaceState(null, '', '/#/board&filters=type%3Abug');
    const options = { focus: 'document:restore', depth: '3', metric: 'tokens', types: 'card,decision', owner: 'operations-warden' };
    const tab: StudioTab = { kind: 'graph', projectName: 'Recovery', options };
    const route = studioRouteForTab(tab, null, 'PROJ-900');
    expect(route).toBe('/projects/PROJ-900/graph?focus=document%3Arestore&depth=3&metric=tokens&types=card%2Cdecision&owner=operations-warden');
    navigateStudioRoute(route!);
    expect(location.hash).toContain('&filters=type%3Abug');
    expect(parseStudioRoute(location.hash)).toEqual({ kind: 'graph', projectSlug: 'PROJ-900', options });

    navigateStudioRoute(studioRouteForTab({ ...tab, options: { ...options, depth: '1' } }, null, 'PROJ-900')!);
    expect(parseStudioRoute(location.hash)).toEqual({ kind: 'graph', projectSlug: 'PROJ-900', options: { ...options, depth: '1' } });
  });

  it('updates dated issue routes and round-trips the return link of a frozen article', () => {
    const fromIssue = { workspaceId: 'ws & review', issueId: 'weekly-2026-11-30' };
    const team = { kind: 'team', teamMemberId: 'magazine', ...fromIssue } as const;
    history.replaceState(null, '', '/#/workspace/team/magazine?workspace=other&issue=weekly-2026-11-23&filters=type%3Abug');
    navigateStudioRoute(studioRouteForTab(team)!);
    expect(parseStudioRoute(location.hash)).toEqual(team);
    expect(location.hash).toBe('#/workspace/team/magazine?workspace=ws+%26+review&issue=weekly-2026-11-30&filters=type%3Abug');

    const article = { scope: 'workspace:ws & review', slug: 'security', revision: 2, fromIssue };
    const link = magazineHref(article, location.hash);
    expect(parseStudioRoute(link)).toEqual({ kind: 'magazine', ...article });
    expect(teamHref(team, link)).toBe(location.hash);
  });

  it('parses every state-bearing primary surface', () => {
    expect(parseStudioRoute('#/board&filters=type%3Abug')).toEqual({
      kind: 'board',
      projectSlug: null,
    });
    expect(parseStudioRoute('#/feed')).toEqual({ kind: 'feed' });
    expect(parseStudioRoute('#/workspace/operations/structure')).toEqual({ kind: 'structure' });
    expect(parseStudioRoute('#/projects/fixture-project/operations/structure?view=container&level=3&overlay=drift&env=Production&focus=unit')).toEqual({ kind: 'structure', projectSlug: 'fixture-project' });
    expect(parseStudioRoute('#/chat-history')).toEqual({ kind: 'chat-history' });
    expect(parseStudioRoute('#/projects/agent-studio/board')).toEqual({
      kind: 'board',
      projectSlug: 'agent-studio',
    });
    expect(parseStudioRoute('#/projects/agent-studio')).toEqual({
      kind: 'hub',
      projectSlug: 'agent-studio',
      section: 'overview',
      page: null,
      folder: null,
    });
    expect(parseStudioRoute('#/projects/agent-studio/wiki?page=concepts%2Frouting.md')).toEqual({
      kind: 'hub',
      projectSlug: 'agent-studio',
      section: 'wiki',
      page: 'concepts/routing.md',
      folder: null,
    });
    expect(parseStudioRoute('#/projects/agent-studio/workbenches/route-lab')).toEqual({
      kind: 'workbench',
      projectSlug: 'agent-studio',
      workbenchId: 'route-lab',
    });
    expect(parseStudioRoute('#/projects/agent-studio/workbenches')).toEqual({
      kind: 'workbenches',
      projectSlug: 'agent-studio',
    });
    expect(parseStudioRoute('#/workbenches')).toEqual({
      kind: 'workbenches',
      projectSlug: null,
    });
    expect(parseStudioRoute('#/epics')).toEqual({
      kind: 'workbenches', projectSlug: null, legacy: true,
    });
    expect(parseStudioRoute('#/projects/agent-studio/epics')).toEqual({
      kind: 'workbenches', projectSlug: 'agent-studio', legacy: true,
    });
    expect(parseStudioRoute('#/tasks/AGT-2291/activity')).toEqual({
      kind: 'task',
      reference: 'AGT-2291',
      pane: 'activity',
      subTab: null,
    });
    expect(parseStudioRoute('#/tasks/AGT-2291')).toEqual({
      kind: 'task',
      reference: 'AGT-2291',
      pane: null,
      subTab: null,
    });
    expect(parseStudioRoute('#/workspace/settings/task-server')).toEqual({
      kind: 'workspace-settings',
      section: 'task-server',
      detail: null,
    });
    expect(parseStudioRoute('#/workspace/settings/tokens/codex')).toEqual({
      kind: 'workspace-settings',
      section: 'tokens',
      detail: 'codex',
    });
     // AGT-5022: Increment 3 pages of the settings sections.
    expect(parseStudioRoute('#/users?approval=apr_1')).toEqual({ kind: 'workspace-settings', section: 'access', detail: null });
    expect(parseStudioRoute('#/installation')).toEqual({ kind: 'workspace-settings', section: 'installation', detail: null });
    expect(parseStudioRoute('#/installation/setup')).toEqual({ kind: 'workspace-settings', section: 'first-run', detail: null });
    expect(parseStudioRoute('#/instructions?project=docs')).toEqual({ kind: 'workspace-settings', section: 'prompts', detail: null });
    expect(parseStudioRoute('#/settings')).toEqual({ kind: 'workspace-settings', section: 'overview', detail: null });
    expect(parseStudioRoute('#/constructor')).toBeNull();
  });

  it('round-trips the Chat route', () => {
    const tab = { kind: 'welcome', page: 'chat' } as const;
    expect(parseStudioRoute('#/chat')).toEqual(tab);
    expect(studioRouteForTab(tab)).toBe('/chat');
  });

  it('builds one hash-path pattern for tabs', () => {
    const cases: [StudioTab, string | null, string][] = [
      [{ kind: 'board', projectName: '__all__' }, null, '/board'],
      [{ kind: 'feed' }, null, '/feed'],
      [{ kind: 'board', projectName: 'Agent Studio' }, null, '/projects/agent-studio/board'],
      [{ kind: 'hub', projectName: 'Agent Studio', section: 'wiki' }, null, '/projects/agent-studio/wiki'],
      [
        { kind: 'workbench', projectName: 'Agent Studio', projectId: 'PROJ-002', workbenchId: 'route lab' },
        null,
        '/projects/PROJ-002/workbenches/route%20lab',
      ],
      [{ kind: 'workbenches', projectName: null }, null, '/workbenches'],
      [{ kind: 'workbenches', projectName: 'Agent Studio' }, null, '/projects/agent-studio/workbenches'],
      [{ kind: 'task', taskKey: 'private::task' }, 'AGT-2291', '/tasks/AGT-2291'],
    ];
    for (const [tab, reference, expected] of cases) {
      expect(studioRouteForTab(tab, reference)).toBe(expected);
    }
  });

  it('round-trips Magazine lists, heads and historical revisions', () => {
    const cases = [
      [{ scope: 'installation' }, '#/magazine/installation'],
      [{ scope: 'workspace:demo', slug: 'release-notes' }, '#/magazine/workspace%3Ademo/release-notes'],
      [{ scope: 'project:PROJ-002', slug: 'release-notes', revision: 1 }, '#/magazine/project%3APROJ-002/release-notes/1'],
      [{ scope: 'project:PROJ-002', slug: 'release-notes', fromProjectHub: true }, '#/magazine/project%3APROJ-002/release-notes?from=project-hub'],
      [{ scope: 'project:PROJ-002', slug: 'release-notes', revision: 1, fromProjectHub: true }, '#/magazine/project%3APROJ-002/release-notes/1?from=project-hub'],
      [{ scope: 'workspace:café & QA', slug: 'release/?#%', revision: 17 }, '#/magazine/workspace%3Acaf%C3%A9%20%26%20QA/release%2F%3F%23%25/17'],
    ] as const;
    for (const [location, href] of cases) {
      const tab = { kind: 'magazine', label: 'Example', ...location } as const;
      expect(magazineHref(location)).toBe(href);
      expect(magazineHref(location, '#/feed&filters=x')).toBe(href + '&filters=x');
      expect(studioRouteForTab(tab)).toBe(href.slice(1));
      expect(parseStudioRoute(href + '&filters=x')).toEqual({ kind: 'magazine', ...location });
    }
  });

  it('ignores the Project Hub return option outside project articles', () => {
    expect(parseStudioRoute('#/magazine/project%3APROJ-002?from=project-hub'))
      .toEqual({ kind: 'magazine', scope: 'project:PROJ-002' });
    expect(parseStudioRoute('#/magazine/workspace%3Ademo/brief/1?from=project-hub'))
      .toEqual({ kind: 'magazine', scope: 'workspace:demo', slug: 'brief', revision: 1 });
  });

  it('rejects malformed Magazine addresses without treating them as head links', () => {
    for (const path of ['/magazine', '/magazine//news', '/magazine/installation//1',
      '/magazine/installation/%ZZ', '/magazine/installation/%2E%2E', '/magazine/%2E%2E/news',
      ...['', '0', '-1', '1.5', '1e2', '01', '2147483648', '1/extra'].map(revision => `/magazine/installation/news/${revision}`)]) {
      expect(parseStudioRoute('#' + path), path).toBeNull();
    }
  });

  it('adds history entries between a Magazine head and a pinned revision', () => {
    history.replaceState(null, '', '/#/magazine/installation/brief');
    const push = vi.spyOn(history, 'pushState');
    navigateStudioRoute('/magazine/installation/brief/1');
    navigateStudioRoute('/magazine/installation/brief/1');
    expect(push).toHaveBeenCalledTimes(1);
    expect(location.hash).toBe('#/magazine/installation/brief/1');
  });

  it('preserves route-local query on the same surface', () => {
    history.replaceState(null, '', '/#/projects/agent-studio/wiki?page=concepts%2Frouting.md&filters=x');
    const replace = vi.spyOn(history, 'replaceState');
    const push = vi.spyOn(history, 'pushState');

    navigateStudioRoute('/projects/agent-studio/wiki');

    expect(replace).not.toHaveBeenCalled();
    expect(push).not.toHaveBeenCalled();
    expect(location.hash).toContain('page=concepts%2Frouting.md');

    replaceStudioRouteQuery({ page: 'README.md', folder: null });
    expect(replace).toHaveBeenCalledTimes(1);
    expect(location.hash).toBe('#/projects/agent-studio/wiki?page=README.md&filters=x');
  });

  it('round-trips the full structure query and removes old focus', () => {
    history.replaceState(null, '', '/#/workspace/operations/structure?view=host&level=1&overlay=health&env=staging&focus=old&filters=x');
    replaceStudioRouteQuery({ view: 'container', level: '3', overlay: 'drift', env: 'production', focus: 'new' });
    expect(location.hash).toBe('#/workspace/operations/structure?view=container&level=3&overlay=drift&env=production&focus=new&filters=x');
    replaceStudioRouteQuery({ focus: null });
    expect(location.hash).toBe('#/workspace/operations/structure?view=container&level=3&overlay=drift&env=production&filters=x');
  });

  it('adds history entries between project and All Projects boards', () => {
    history.replaceState(null, '', '/#/projects/agent-studio/board&filters=x');
    const replace = vi.spyOn(history, 'replaceState');
    const push = vi.spyOn(history, 'pushState');

    navigateStudioRoute('/board');

    expect(push).toHaveBeenCalledTimes(1);
    expect(replace).not.toHaveBeenCalled();
    expect(location.hash).toBe('#/board&filters=x');

    navigateStudioRoute('/projects/agent-studio/board');

    expect(push).toHaveBeenCalledTimes(2);
    expect(location.hash).toBe('#/projects/agent-studio/board&filters=x');
  });

  it('canonicalizes a route-less cold boot without adding a history entry', () => {
    history.replaceState(null, '', '/');
    const replace = vi.spyOn(history, 'replaceState');
    const push = vi.spyOn(history, 'pushState');

    navigateStudioRoute('/board');

    expect(replace).toHaveBeenCalledTimes(1);
    expect(push).not.toHaveBeenCalled();
    expect(location.hash).toBe('#/board');
  });

  it('switches the Task pane in place, keeping the history state and sibling segments', () => {
    const taskHistoryState = { studioTaskPager: { lane: '5-human-review', index: 2 } };
    history.replaceState(taskHistoryState, '', '/#/tasks/AGT-2291&filters=x');
    const replace = vi.spyOn(history, 'replaceState');
    const push = vi.spyOn(history, 'pushState');

    replaceTaskPaneRoute('AGT-2291', 'team');

    expect(replace).toHaveBeenCalledTimes(1);
    expect(push).not.toHaveBeenCalled();
    expect(history.state).toEqual(taskHistoryState);
    expect(location.hash).toBe('#/tasks/AGT-2291/team&filters=x');
    expect(parseStudioRoute(location.hash)).toEqual({ kind: 'task', reference: 'AGT-2291', pane: 'team', subTab: null });

    replaceTaskPaneRoute('AGT-2291', null);
    expect(location.hash).toBe('#/tasks/AGT-2291&filters=x');
  });

  it('parses every Task pane path and rejects an unknown pane', () => {
    for (const pane of ['overview', 'brief', 'concept', 'code', 'tests', 'delivery', 'pictures', 'team', 'activity', 'cost', 'related'] as const) {
      expect(parseStudioRoute(`#/tasks/AGT-2408/${pane}`)).toEqual({ kind: 'task', reference: 'AGT-2408', pane, subTab: null });
    }
    expect(parseStudioRoute('#/tasks/AGT-2408/history')).toBeNull();
  });

  // AGT-5021: every old `?view=<tab>:<inspector>` address opens the pane that now shows its content.
  const legacyViews: [string, { pane: string; subTab: string | null }][] = [
    ['overview:protocol', { pane: 'overview', subTab: 'overview' }],
    ['overview:task', { pane: 'brief', subTab: 'prompt' }],
    ['overview:activity', { pane: 'activity', subTab: null }],
    ['overview:chat', { pane: 'overview', subTab: 'overview' }],
    ['description:protocol', { pane: 'brief', subTab: 'description' }],
    ['concept:protocol', { pane: 'concept', subTab: 'concept' }],
    ['timeline:activity', { pane: 'activity', subTab: 'timeline' }],
    ['evidence:protocol', { pane: 'team', subTab: 'evidence' }],
    ['code-review:activity', { pane: 'team', subTab: 'code-review' }],
    ['unknown:activity', { pane: 'activity', subTab: null }],
  ];
  it.each(legacyViews)('maps the old ?view=%s address to its pane', (view, expected) => {
    expect(parseStudioRoute(`#/tasks/AGT-2574?view=${encodeURIComponent(view)}`))
      .toEqual({ kind: 'task', reference: 'AGT-2574', ...expected, legacyView: true });
  });
});
