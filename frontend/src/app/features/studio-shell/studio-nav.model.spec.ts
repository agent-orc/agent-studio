import { describe, expect, it } from 'vitest';
import { STUDIO_NAV_GROUPS, resolveStudioNav, studioNavItem, studioNavStartTarget, visibleNavGroups } from './studio-nav.model';

describe('Increment 3 shell mapping (AGT-5019)', () => {
  it('lists the four groups and their items in prototype order', () => {
    expect(STUDIO_NAV_GROUPS.map(group => [group.label, group.items.map(item => item.label)])).toEqual([
      ['Work', ['Overview', 'Journal', 'Taskboard', 'Projects', 'Goals', 'Decisions', 'Progress & Story', 'Benchmark', 'Chat']],
      ['Context', ['Documents', 'Wiki', 'Team', 'Instructions']],
      ['Run', ['Development', 'Delivery', 'Builds & tests', 'Code quality', 'Operations', 'Insights']],
      ['Administration', ['Users', 'Installation', 'Workspace settings', 'Style system']],
    ]);
  });

  it('shows product and approver sessions only the Work and Context items they could reach before', () => {
    expect(visibleNavGroups(true)).toBe(STUDIO_NAV_GROUPS);
    expect(visibleNavGroups(false).map(group => [group.label, group.items.map(item => item.label)])).toEqual([
      ['Work', ['Overview', 'Taskboard', 'Projects', 'Goals', 'Chat']],
      ['Context', ['Documents', 'Wiki', 'Team']],
    ]);
  });

  it('lists Workspaces before Projects only when the header has no workspace name (AGT-5561)', () => {
    const ids = (groups: typeof STUDIO_NAV_GROUPS) => groups.flatMap(group => group.items.map(entry => entry.id));
    expect(ids(visibleNavGroups(true))).not.toContain('workspaces');
    for (const operator of [true, false]) {
      const work = visibleNavGroups(operator, true)[0].items.map(entry => entry.id);
      expect(work.indexOf('workspaces')).toBe(work.indexOf('projects') - 1);
    }
    expect(studioNavStartTarget('workspaces')).toEqual({ kind: 'workspaces' });
    expect(resolveStudioNav({ kind: 'welcome', page: 'workspaces' }, '')).toEqual({ item: 'workspaces', view: 'workspaces' });
  });

  it('puts Goals in the Work group for every session (AGT-5288, U9)', () => {
    const groupOf = (groups: typeof STUDIO_NAV_GROUPS) => groups.find(group => group.items.some(entry => entry.id === 'goals'))?.id;
    expect(groupOf(STUDIO_NAV_GROUPS)).toBe('work');
    expect(groupOf(visibleNavGroups(false))).toBe('work');
    expect(studioNavItem('goals').operatorOnly).toBeUndefined();
  });

  it('puts Progress & Story after Decisions for owner and operator sessions (AGT-5026)', () => {
    const work = STUDIO_NAV_GROUPS[0].items.map(entry => entry.id);
    expect(work.indexOf('progress')).toBe(work.indexOf('decisions') + 1);
    expect(studioNavItem('progress').operatorOnly).toBe(true);
    expect(studioNavItem('progress').views.map(view => view.label)).toEqual(['Progress & Story']);
  });

  it('puts the Benchmark board after Progress & Story for owner and operator sessions (AGT-5182)', () => {
    const work = STUDIO_NAV_GROUPS[0].items.map(entry => entry.id);
    expect(work.indexOf('benchmark')).toBe(work.indexOf('progress') + 1);
    expect(studioNavItem('benchmark').operatorOnly).toBe(true);
    expect(studioNavItem('benchmark').views[0].target).toEqual({ kind: 'benchmark' });
    expect(resolveStudioNav({ kind: 'welcome', page: 'benchmark' }, '')).toEqual({ item: 'benchmark', view: 'benchmark' });
  });

  it('puts the Journal after Overview for owner and operator sessions (AGT-5599)', () => {
    const work = STUDIO_NAV_GROUPS[0].items.map(entry => entry.id);
    expect(work.indexOf('journal')).toBe(work.indexOf('overview') + 1);
    expect(studioNavItem('journal').operatorOnly).toBe(true);
    expect(studioNavStartTarget('journal')).toEqual({ kind: 'journal' });
    expect(resolveStudioNav({ kind: 'welcome', page: 'journal', projectName: 'A' }, '')).toEqual({ item: 'journal', view: 'journal' });
  });

  it('gives Decisions one view tab per Increment 3 tab (AGT-5020)', () => {
    expect(studioNavItem('decisions').views.map(view => [view.id, view.label])).toEqual([
      ['needs', 'Needs decision'], ['log', 'Decision log'], ['changes', 'Changes'], ['activity', 'Activity'],
    ]);
  });

  it('opens the current view the card names for each item', () => {
    const first = (id: Parameters<typeof studioNavItem>[0]) => studioNavStartTarget(id);
    expect(first('overview')).toEqual({ kind: 'overview' });
    expect(first('taskboard')).toEqual({ kind: 'board' });
    expect(first('decisions')).toEqual({ kind: 'decisions', view: 'needs' });
    expect(first('progress')).toEqual({ kind: 'progress' });
    expect(first('chat')).toEqual({ kind: 'chat' });
    expect(first('documents')).toEqual({ kind: 'documents' });
    expect(first('wiki')).toEqual({ kind: 'wiki' });
    expect(first('goals')).toEqual({ kind: 'goals' });
    expect(first('team')).toEqual({ kind: 'team' });
    expect(first('instructions')).toEqual({ kind: 'instructions' });
    expect(first('development')).toEqual({ kind: 'run', tab: { kind: 'welcome', page: 'development', view: 'overview' } });
    expect(first('delivery')).toEqual({ kind: 'run', tab: { kind: 'welcome', page: 'delivery', view: 'environments' } });
    expect(first('operations')).toEqual({ kind: 'run', tab: { kind: 'welcome', page: 'operations', view: 'overview' } });
    expect(first('insights')).toEqual({ kind: 'hub', section: 'cycle-time' });
    expect(first('users')).toEqual({ kind: 'settings', section: 'access' });
    expect(first('installation')).toEqual({ kind: 'settings', section: 'installation' });
    expect(first('settings')).toEqual({ kind: 'settings', section: 'overview' });
  });

  it('opens the Increment 3 Run pages first and keeps the views they replaced as later tabs (AGT-5023)', () => {
    const views = (id: Parameters<typeof studioNavItem>[0]) => studioNavItem(id).views.map(view => view.label);
    expect(views('development')).toEqual(['Overview', 'Completed', 'Hosts & slots', 'Usage', 'Security', 'Integration', 'Git', 'Project URLs']);
    expect(views('delivery')).toEqual(['Studio version', 'Environments', 'Deploy flow', 'Deploy history', 'Runbooks', 'Releases', 'Deployment matrix', 'Project deploy']);
    expect(views('operations')).toEqual(['Overview', 'Topology', 'Infrastructure', 'Monitoring', 'Security', 'Incidents', 'Recovery', 'Distribution', 'Remote hosts', 'Project operations', 'Environment']);
    expect(resolveStudioNav({ kind: 'welcome', page: 'operations', view: 'backups' }, 'overview')).toEqual({ item: 'operations', view: 'recovery' });
    expect(studioNavItem('operations').views[1].target).toEqual({ kind: 'structure' });
    for (const [page, view] of [['development', 'hosts'], ['delivery', 'history'], ['delivery', 'studio-version'], ['operations', 'recovery'], ['operations', 'distribution']] as const) {
      expect(resolveStudioNav({ kind: 'welcome', page, view } as never, 'overview')).toEqual({ item: page, view });
    }
  });

  it('lists Improvements first under Insights while the item still opens Cycle time (AGT-5423)', () => {
    const insights = studioNavItem('insights');
    expect(insights.views.map(view => view.label)).toEqual(['Improvements', 'Cycle time', 'Token usage', 'Graph']);
    expect(insights.views[0].target).toEqual({ kind: 'hub', section: 'improvements' });
    expect(insights.operatorOnly).toBe(true);
    expect(studioNavStartTarget('insights')).toEqual({ kind: 'hub', section: 'cycle-time' });
  });

  it('opens Style system as an operator view', () => {
    expect(studioNavItem('style-system').views[0].target).toEqual({ kind: 'style-system' });
    expect(resolveStudioNav({ kind: 'welcome', page: 'style-system' }, '')).toEqual({ item: 'style-system', view: 'style-system' });
  });

  it('opens Users, Installation and Instructions on their own pages (AGT-5022)', () => {
    expect(studioNavItem('users').views[0].target).toEqual({ kind: 'settings', section: 'access' });
    expect(studioNavItem('installation').views[0].target).toEqual({ kind: 'settings', section: 'installation' });
    expect(studioNavItem('instructions').views[0].target).toEqual({ kind: 'instructions' });
  });

  it.each([
    ['no view', null, 'overview', null, { item: 'overview', view: 'overview' }],
    ['welcome', { kind: 'welcome' }, 'overview', null, { item: 'overview', view: 'overview' }],
    ['project directory', { kind: 'welcome', page: 'projects' }, 'overview', null, { item: 'projects', view: 'projects' }],
    ['chat', { kind: 'welcome', page: 'chat' }, 'overview', null, { item: 'chat', view: 'chat' }],
    ['chat sessions', { kind: 'welcome', page: 'chats' }, 'overview', null, { item: 'overview', view: 'chats' }],
    ['progress and story', { kind: 'welcome', page: 'progress', projectName: 'A' }, 'overview', null, { item: 'progress', view: 'progress' }],
    ['feed', { kind: 'feed' }, 'overview', null, { item: 'overview', view: 'feed' }],
    ['task detail', { kind: 'task', taskKey: 'a::AGT-1' }, 'overview', null, { item: 'taskboard', view: 'board' }],
    ['decision record', { kind: 'decision-record', id: 'DEC-AGT-1' }, 'overview', null, { item: 'decisions', view: 'log' }],
    ['old decision desk', { kind: 'decision-desk' }, 'overview', null, { item: 'decisions', view: 'needs' }],
    ['decision log tab', { kind: 'decision-desk', view: 'log' }, 'overview', null, { item: 'decisions', view: 'log' }],
    ['decision changes tab', { kind: 'decision-desk', view: 'changes' }, 'overview', null, { item: 'decisions', view: 'changes' }],
    ['decision activity tab', { kind: 'decision-desk', view: 'activity' }, 'overview', null, { item: 'decisions', view: 'activity' }],
    ['dossier', { kind: 'workbench', projectName: 'A', workbenchId: 'w' }, 'overview', null, { item: 'documents', view: 'documents' }],
    ['project overview', { kind: 'hub', projectName: 'A' }, 'overview', 'overview', { item: 'projects', view: null }],
    ['git view', { kind: 'hub', projectName: 'A', section: 'git' }, 'overview', 'git', { item: 'development', view: 'git' }],
    ['project deploy alias', { kind: 'hub', projectName: 'A', section: 'deployment' }, 'overview', 'deploy', { item: 'delivery', view: 'deploy' }],
    ['other project section', { kind: 'hub', projectName: 'A', section: 'security' }, 'overview', 'security', { item: 'projects', view: null }],
    ['goals', { kind: 'team', teamMemberId: 'goals:PROJ-1' }, 'overview', null, { item: 'goals', view: 'goals' }],
    ['workspace goals', { kind: 'team', teamMemberId: 'goals' }, 'overview', null, { item: 'goals', view: 'goals' }],
    ['goal page', { kind: 'goal', projectName: 'PROJ-1', goalKey: 'AGT-G1' }, 'overview', null, { item: 'goals', view: 'goals' }],
    ['improvements', { kind: 'hub', projectName: 'A', section: 'improvements' }, 'overview', 'improvements', { item: 'insights', view: 'improvements' }],
    ['cycle time', { kind: 'hub', projectName: 'A', section: 'cycle-time' }, 'overview', 'cycle-time', { item: 'insights', view: 'cycle-time' }],
    ['workspace insights', { kind: 'welcome', page: 'insights' }, 'overview', null, { item: 'insights', view: 'cycle-time' }],
    ['workspace wiki', { kind: 'welcome', page: 'wiki' }, 'overview', null, { item: 'wiki', view: 'wiki' }],
    ['team member', { kind: 'team', teamMemberId: 'ada' }, 'overview', null, { item: 'team', view: 'team' }],
    ['structure', { kind: 'structure' }, 'overview', null, { item: 'operations', view: 'structure' }],
    ['graph', { kind: 'graph', projectName: null, options: {} }, 'overview', null, { item: 'insights', view: 'graph' }],
    ['access settings', { kind: 'workspace-settings' }, 'access', null, { item: 'users', view: 'access' }],
    ['remote hosts', { kind: 'workspace-settings' }, 'remote-hosts', null, { item: 'operations', view: 'hosts' }],
    ['first run', { kind: 'workspace-settings' }, 'first-run', null, { item: 'installation', view: 'installation' }],
    ['instructions page', { kind: 'workspace-settings' }, 'prompts', null, { item: 'instructions', view: 'prompts' }],
    ['project instructions', { kind: 'hub', projectName: 'A', section: 'prompts' }, 'overview', 'prompts', { item: 'instructions', view: 'prompts' }],
    ['project wiki', { kind: 'hub', projectName: 'A', section: 'wiki' }, 'overview', 'wiki', { item: 'wiki', view: 'wiki' }],
    ['settings overview', { kind: 'workspace-settings' }, 'overview', null, { item: 'settings', view: 'settings' }],
    ['other settings', { kind: 'workspace-settings' }, 'caps', null, { item: 'settings', view: 'settings' }],
    ['appearance', { kind: 'workspace-settings' }, 'appearance', null, { item: 'settings', view: 'settings' }],
  ] as const)('places %s under its sidebar item', (_label, tab, section, rail, expected) => {
    expect(resolveStudioNav(tab, section, rail)).toEqual(expected);
  });
});
