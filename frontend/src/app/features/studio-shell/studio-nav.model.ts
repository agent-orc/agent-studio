import type { DecisionsView, RunPageTab, StudioTab } from '../../core/navigation/studio-tab';
import { WORKSPACE_SETTINGS_PAGE_TITLES, workspaceSettingsPage, type WorkspaceSettingsSection } from '../../core/workspace/workspace-overlays.service';

/**
 * Increment 3 sidebar (AGT-5019, docs/design/README.md "Shell mapping").
 *
 * The sidebar names areas; each area opens an existing Studio view until its
 * area card replaces it (AGT-5020 to AGT-5023). AGT-5020 replaced the Work
 * group: Overview across all projects, the Taskboard in Plan / Run / Decide,
 * the Projects list and one Decisions area with a tab per hash route.
 * AGT-5026 added Progress & Story after Decisions (owner decision E7),
 * AGT-5182 the Benchmark board after it. AGT-5288 (U9) moved Goals from
 * Context to Work, after Projects. AGT-5599 added the Journal after Overview.
 * AGT-5023 replaced the first views of Development, Delivery and Operations
 * with the Increment 3 Run pages; the views they opened before follow as
 * further tabs. An area with more than one
 * view shows the others as view tabs in the view bar, so every view the
 * retired activity bar, Explorer tree, tab strip and More menu reached stays
 * reachable from the sidebar.
 */
export type StudioNavItemId =
  | 'overview' | 'journal' | 'taskboard' | 'workspaces' | 'projects' | 'decisions' | 'progress' | 'benchmark' | 'chat'
  | 'documents' | 'wiki' | 'goals' | 'team' | 'instructions'
  | 'development' | 'delivery' | 'builds-tests' | 'code-quality' | 'operations' | 'insights'
  | 'users' | 'installation' | 'settings' | 'style-system';

/** What a sidebar item or view tab opens. Project views use the scoped project. */
export type StudioNavTarget =
  | { kind: 'overview' }
  | { kind: 'feed' }
  | { kind: 'chats' }
  | { kind: 'magazine' }
  | { kind: 'board' }
  | { kind: 'projects' }
  | { kind: 'workspaces' }
  | { kind: 'decisions'; view: DecisionsView }
  | { kind: 'progress' }
  | { kind: 'journal' }
  | { kind: 'benchmark' }
  | { kind: 'run'; tab: RunPageTab }
  | { kind: 'chat' }
  | { kind: 'style-system' }
  | { kind: 'documents' }
  | { kind: 'wiki' }
  | { kind: 'instructions' }
  | { kind: 'hub'; section: string }
  | { kind: 'goals' }
  | { kind: 'team' }
  | { kind: 'settings'; section: WorkspaceSettingsSection }
  | { kind: 'deployment-dashboard' }
  | { kind: 'structure' }
  | { kind: 'environment' }
  | { kind: 'graph' };

interface StudioNavView {
  readonly id: string;
  readonly label: string;
  readonly target: StudioNavTarget;
}

export interface StudioNavItem {
  readonly id: StudioNavItemId;
  readonly label: string;
  readonly views: readonly StudioNavView[];
  /** Id of the view the sidebar item opens; the first view when absent. */
  readonly startView?: string;
  /** Shown only to owner and operator sessions; product and approver sessions never reached these views. */
  readonly operatorOnly?: true;
}

export interface StudioNavGroup {
  readonly id: 'work' | 'context' | 'run' | 'administration';
  readonly label: string;
  readonly items: readonly StudioNavItem[];
}

function item(id: StudioNavItemId, label: string, ...views: StudioNavView[]): StudioNavItem {
  return { id, label, views };
}

function operatorItem(id: StudioNavItemId, label: string, ...views: StudioNavView[]): StudioNavItem {
  return { id, label, views, operatorOnly: true };
}

function view(id: string, label: string, target: StudioNavTarget): StudioNavView {
  return { id, label, target };
}

export const STUDIO_NAV_GROUPS: readonly StudioNavGroup[] = [
  {
    id: 'work', label: 'Work', items: [
      item('overview', 'Overview',
        view('overview', 'Overview', { kind: 'overview' }),
        view('feed', 'Activity', { kind: 'feed' }),
        view('chats', 'Chat sessions', { kind: 'chats' }),
        view('magazine', 'Magazine', { kind: 'magazine' })),
      operatorItem('journal', 'Journal', view('journal', 'Journal', { kind: 'journal' })),
      item('taskboard', 'Taskboard', view('board', 'Board', { kind: 'board' })),
      item('projects', 'Projects', view('projects', 'Projects', { kind: 'projects' })),
      // AGT-5288 (U9): Goals moved here from Context; goal steering is work, not reference.
      item('goals', 'Goals', view('goals', 'Goals', { kind: 'goals' })),
      operatorItem('decisions', 'Decisions',
        view('needs', 'Needs decision', { kind: 'decisions', view: 'needs' }),
        view('log', 'Decision log', { kind: 'decisions', view: 'log' }),
        view('changes', 'Changes', { kind: 'decisions', view: 'changes' }),
        view('activity', 'Activity', { kind: 'decisions', view: 'activity' })),
      operatorItem('progress', 'Progress & Story', view('progress', 'Progress & Story', { kind: 'progress' })),
      operatorItem('benchmark', 'Benchmark', view('benchmark', 'Benchmark', { kind: 'benchmark' })),
      item('chat', 'Chat', view('chat', 'Chat', { kind: 'chat' })),
    ],
  },
  {
    id: 'context', label: 'Context', items: [
      item('documents', 'Documents', view('documents', 'Documents', { kind: 'documents' })),
      item('wiki', 'Wiki', view('wiki', 'Wiki', { kind: 'wiki' })),
      item('team', 'Team', view('team', 'Team', { kind: 'team' })),
      operatorItem('instructions', 'Instructions', view('prompts', 'Instructions', { kind: 'instructions' })),
    ],
  },
  {
    id: 'run', label: 'Run', items: [
      operatorItem('development', 'Development',
        view('overview', 'Overview', { kind: 'run', tab: { kind: 'welcome', page: 'development', view: 'overview' } }),
        view('completed', 'Completed', { kind: 'run', tab: { kind: 'welcome', page: 'development', view: 'completed' } }),
        view('hosts', 'Hosts & slots', { kind: 'run', tab: { kind: 'welcome', page: 'development', view: 'hosts' } }),
        view('usage', 'Usage', { kind: 'run', tab: { kind: 'welcome', page: 'development', view: 'usage' } }),
        view('security', 'Security', { kind: 'run', tab: { kind: 'welcome', page: 'development', view: 'security' } }),
        view('integration', 'Integration', { kind: 'hub', section: 'integration' }),
        view('git', 'Git', { kind: 'hub', section: 'git' }),
        view('urls', 'Project URLs', { kind: 'hub', section: 'project-urls' })),
      // AGT-5538: Studio version is the first tab; the sidebar item and `#/delivery` still open Environments.
      { ...operatorItem('delivery', 'Delivery',
        view('studio-version', 'Studio version', { kind: 'run', tab: { kind: 'welcome', page: 'delivery', view: 'studio-version' } }),
        view('environments', 'Environments', { kind: 'run', tab: { kind: 'welcome', page: 'delivery', view: 'environments' } }),
        view('flow', 'Deploy flow', { kind: 'run', tab: { kind: 'welcome', page: 'delivery', view: 'flow' } }),
        view('history', 'Deploy history', { kind: 'run', tab: { kind: 'welcome', page: 'delivery', view: 'history' } }),
        view('runbooks', 'Runbooks', { kind: 'run', tab: { kind: 'welcome', page: 'delivery', view: 'runbooks' } }),
        view('releases', 'Releases', { kind: 'hub', section: 'releases' }),
        view('deployments', 'Deployment matrix', { kind: 'deployment-dashboard' }),
        view('deploy', 'Project deploy', { kind: 'hub', section: 'deploy' })), startView: 'environments' },
      operatorItem('builds-tests', 'Builds & tests',
        view('builds-tests', 'Builds & tests', { kind: 'hub', section: 'builds-tests' })),
      operatorItem('code-quality', 'Code quality',
        view('code-quality', 'Code quality', { kind: 'hub', section: 'code-quality' })),
      operatorItem('operations', 'Operations',
        view('overview', 'Overview', { kind: 'run', tab: { kind: 'welcome', page: 'operations', view: 'overview' } }),
        view('structure', 'Topology', { kind: 'structure' }),
        view('infrastructure', 'Infrastructure', { kind: 'run', tab: { kind: 'welcome', page: 'operations', view: 'infrastructure' } }),
        view('monitoring', 'Monitoring', { kind: 'run', tab: { kind: 'welcome', page: 'operations', view: 'monitoring' } }),
        view('security', 'Security', { kind: 'run', tab: { kind: 'welcome', page: 'operations', view: 'security' } }),
        view('incidents', 'Incidents', { kind: 'run', tab: { kind: 'welcome', page: 'operations', view: 'incidents' } }),
        view('recovery', 'Recovery', { kind: 'run', tab: { kind: 'welcome', page: 'operations', view: 'recovery' } }),
        // AGT-5248: quota distribution windows, moves and rounds with undo.
        view('distribution', 'Distribution', { kind: 'run', tab: { kind: 'welcome', page: 'operations', view: 'distribution' } }),
        view('hosts', 'Remote hosts', { kind: 'settings', section: 'remote-hosts' }),
        view('project-operations', 'Project operations', { kind: 'hub', section: 'operations' }),
        view('environment', 'Environment', { kind: 'environment' })),
      // AGT-5423: Improvements is the first tab; the sidebar item still opens Cycle time.
      { ...operatorItem('insights', 'Insights',
        view('improvements', 'Improvements', { kind: 'hub', section: 'improvements' }),
        view('cycle-time', 'Cycle time', { kind: 'hub', section: 'cycle-time' }),
        view('tokens', 'Token usage', { kind: 'hub', section: 'token-usage' }),
        view('graph', 'Graph', { kind: 'graph' })), startView: 'cycle-time' },
    ],
  },
  {
    id: 'administration', label: 'Administration', items: [
      operatorItem('users', 'Users', view('access', 'Users', { kind: 'settings', section: 'access' })),
      operatorItem('installation', 'Installation', view('installation', 'Installation', { kind: 'settings', section: 'installation' })),
      operatorItem('settings', 'Workspace settings', view('settings', 'Workspace settings', { kind: 'settings', section: 'overview' })),
      operatorItem('style-system', 'Style system', view('style-system', 'Style system', { kind: 'style-system' })),
    ],
  },
];

/** Title of the page a Workspace settings section shows on (AGT-5022). */
export function workspaceSettingsPageTitle(section: string): string {
  return WORKSPACE_SETTINGS_PAGE_TITLES[workspaceSettingsPage(section)];
}

/**
 * AGT-5561: the header's workspace name opens the Workspaces page. The compact
 * header has no workspace name, so the navigation lists the page there only.
 */
const WORKSPACES_ITEM = item('workspaces', 'Workspaces', view('workspaces', 'Workspaces', { kind: 'workspaces' }));

const STUDIO_NAV_ITEMS: readonly StudioNavItem[] = [...STUDIO_NAV_GROUPS.flatMap(group => group.items), WORKSPACES_ITEM];

/**
 * The groups a session sees: operator-only items drop out, and so does a group
 * left empty. `workspaces` adds the Workspaces page before Projects.
 */
export function visibleNavGroups(operator: boolean, workspaces = false): readonly StudioNavGroup[] {
  const groups = workspaces ? STUDIO_NAV_GROUPS.map(group => ({
    ...group, items: group.items.flatMap(entry => entry.id === 'projects' ? [WORKSPACES_ITEM, entry] : [entry]),
  })) : STUDIO_NAV_GROUPS;
  if (operator) return groups;
  return groups
    .map(group => ({ ...group, items: group.items.filter(entry => !entry.operatorOnly) }))
    .filter(group => group.items.length > 0);
}

export function studioNavItem(id: StudioNavItemId): StudioNavItem {
  return STUDIO_NAV_ITEMS.find(candidate => candidate.id === id)!;
}

/** What a click on the sidebar item opens. */
export function studioNavStartTarget(id: StudioNavItemId): StudioNavTarget {
  const { views, startView } = studioNavItem(id);
  return (views.find(candidate => candidate.id === startView) ?? views[0]).target;
}

/** The sidebar item and view tab that own the active view. */
export interface StudioNavLocation {
  readonly item: StudioNavItemId;
  /** The matching view tab, or null when the area shows a view it has no tab for. */
  readonly view: string | null;
}

const HUB_RAIL_LOCATIONS: Readonly<Record<string, StudioNavLocation>> = {
  // AGT-5020: Overview spans all projects; a project's hub opens from the Projects list.
  overview: { item: 'projects', view: null },
  wiki: { item: 'wiki', view: 'wiki' },
  integration: { item: 'development', view: 'integration' },
  git: { item: 'development', view: 'git' },
  'project-urls': { item: 'development', view: 'urls' },
  deploy: { item: 'delivery', view: 'deploy' },
  releases: { item: 'delivery', view: 'releases' },
  'studio-releases': { item: 'delivery', view: 'releases' },
  operations: { item: 'operations', view: 'project-operations' },
  'code-quality': { item: 'code-quality', view: 'code-quality' },
  'builds-tests': { item: 'builds-tests', view: 'builds-tests' },
  'test-quality': { item: 'builds-tests', view: 'builds-tests' },
  'test-runs': { item: 'builds-tests', view: 'builds-tests' },
  improvements: { item: 'insights', view: 'improvements' },
  'cycle-time': { item: 'insights', view: 'cycle-time' },
  'token-usage': { item: 'insights', view: 'tokens' },
  prompts: { item: 'instructions', view: 'prompts' },
};

const SETTINGS_LOCATIONS: Readonly<Partial<Record<string, StudioNavLocation>>> = {
  access: { item: 'users', view: 'access' },
  installation: { item: 'installation', view: 'installation' },
  'first-run': { item: 'installation', view: 'installation' },
  prompts: { item: 'instructions', view: 'prompts' },
  'remote-hosts': { item: 'operations', view: 'hosts' },
};

/**
 * Resolve which sidebar item and view tab the active view belongs to.
 * `hubRail` is the Project Hub rail the active hub view resolves to (the shell
 * owns that lookup); it is ignored for other views.
 */
export function resolveStudioNav(tab: StudioTab | null, settingsSection: string, hubRail: string | null = null): StudioNavLocation {
  if (!tab) return { item: 'overview', view: 'overview' };
  switch (tab.kind) {
    case 'welcome':
      if (tab.page === 'style-system') return { item: 'style-system', view: 'style-system' };
      if (tab.page === 'chat') return { item: 'chat', view: 'chat' };
      if (tab.page === 'projects') return { item: 'projects', view: 'projects' };
      if (tab.page === 'workspaces') return { item: 'workspaces', view: 'workspaces' };
      if (tab.page === 'progress') return { item: 'progress', view: 'progress' };
      if (tab.page === 'journal') return { item: 'journal', view: 'journal' };
      if (tab.page === 'benchmark') return { item: 'benchmark', view: 'benchmark' };
      if (tab.page === 'insights') return { item: 'insights', view: 'cycle-time' };
      if (tab.page === 'wiki') return { item: 'wiki', view: 'wiki' };
      if (tab.page === 'development' || tab.page === 'delivery' || tab.page === 'operations')
        return { item: tab.page, view: tab.view === 'backups' ? 'recovery' : tab.view };
      return { item: 'overview', view: tab.page === 'chats' ? 'chats' : 'overview' };
    case 'feed': return { item: 'overview', view: 'feed' };
    case 'magazine': return { item: 'overview', view: 'magazine' };
    case 'board':
    case 'task':
    case 'activity':
      return { item: 'taskboard', view: 'board' };
    case 'hub': return HUB_RAIL_LOCATIONS[hubRail ?? tab.section ?? 'overview'] ?? { item: 'projects', view: null };
    case 'decision-desk': return { item: 'decisions', view: tab.view ?? 'needs' };
    case 'decision-record': return { item: 'decisions', view: 'log' };
    case 'workbenches':
    case 'workbench':
      return { item: 'documents', view: 'documents' };
    case 'team':
      // `goals` is the workspace-wide Goals (AGT-5116), `goals:<project>` one project's.
      return tab.teamMemberId === 'goals' || tab.teamMemberId?.startsWith('goals:')
        ? { item: 'goals', view: 'goals' }
        : { item: 'team', view: 'team' };
    case 'goal': return { item: 'goals', view: 'goals' };
    case 'url-preview': return { item: 'development', view: 'urls' };
    case 'diff': return { item: 'development', view: null };
    case 'deployment-dashboard': return { item: 'delivery', view: 'deployments' };
    case 'structure': return { item: 'operations', view: 'structure' };
    case 'graph': return { item: 'insights', view: 'graph' };
    case 'workspace-settings': return SETTINGS_LOCATIONS[settingsSection] ?? { item: 'settings', view: 'settings' };
  }
}
