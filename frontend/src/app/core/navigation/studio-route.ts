import { graphQuery, readGraphOptions, workbenchItemFocus, type GraphOptions } from './graph-route-options';
import { routeSegmentOf, withRouteSegment } from './url-hash.util';
import { studioProjectSlug } from './studio-project-slug.util';
import { DECISIONS_VIEWS, RUN_AREA_VIEWS, isRunArea, isRunAreaView, type DecisionRecordTab, type DecisionsView, type GoalTab, type MagazineLocation, type RunPageTab, type StudioTab, type TeamTab, type WorkspacePage } from './studio-tab';
import { isTaskPaneTail, paneTailOfTask, taskPaneFromPath, taskPaneForLegacyView, taskPanePath, type TaskDetailPane, type TaskDetailSubTab } from './task-detail-pane';

const SETTINGS_PAGE_SECTIONS: Readonly<Record<string, string>> = {
  users: 'access',
  installation: 'installation',
  instructions: 'prompts',
  settings: 'overview',
};

export type StudioRoute =
  | { kind: 'board'; projectSlug: string | null }
  | { kind: 'feed' }
  | { kind: 'decision-desk'; view?: DecisionsView }
  | DecisionRecordTab
  | ({ kind: 'magazine' } & MagazineLocation)
  /** Retired Chat History tab; the app redirects it to the Chat sessions view. */
  | { kind: 'chat-history' }
  | { kind: 'welcome'; page?: WorkspacePage }
  | { kind: 'hub'; projectSlug: string; section: string; page: string | null; folder: string | null }
  | { kind: 'graph'; projectSlug: string | null; options: GraphOptions }
  | { kind: 'workbenches'; projectSlug: string | null; legacy?: true }
  | { kind: 'workbench'; projectSlug: string; workbenchId: string; objectFocus?: string }
  /**
   * A task, on the pane its path names (`/tasks/<key>/<pane>`) or, without
   * one, on the pane its lane calls for. `legacyView` marks an old
   * `?view=<tab>:<inspector>` address mapped onto a pane, which the app
   * rewrites to the pane path.
   */
  | { kind: 'task'; reference: string; pane: TaskDetailPane | null; subTab: TaskDetailSubTab | null; legacyView?: true }
  | { kind: 'workspace-settings'; section: string; detail: string | null }
  | { kind: 'deployment-dashboard' }
  | { kind: 'structure'; projectSlug?: string }
  /** AGT-5026: `#/progress` shows the scoped project, `#/progress/<project>` names one. */
  | { kind: 'progress'; projectSlug?: string }
  /** AGT-5599: `#/journal` covers the header workspace, `#/journal/<project>` one project. */
  | { kind: 'journal'; projectSlug?: string }
  /** AGT-5023: the Run pages `#/development`, `#/delivery`, `#/operations`, each tab at `#/<area>/<view>`. */
  | RunPageTab
  | TeamTab
  /** AGT-5288: the page of one goal, `#/goals/<project>/<goalKey>`. */
  | GoalTab;

/**
 * Parse the single canonical Studio route from the shared hash segment model.
 *
 * Route-local state is expressed as a query on the hash path. Independent
 * cross-surface state, currently board filters, remains a sibling hash
 * key-value segment and is therefore ignored here.
 */
export function parseStudioRoute(hash: string): StudioRoute | null {
  const raw = routeSegmentOf(hash);
  if (!raw) return null;
  const queryIndex = raw.indexOf('?');
  const path = queryIndex >= 0 ? raw.slice(0, queryIndex) : raw;
  const query = new URLSearchParams(queryIndex >= 0 ? raw.slice(queryIndex + 1) : '');
  if (path === '/magazine' || path.startsWith('/magazine/')) return parseMagazineRoute(path, query);
  const segments = path.split('/').filter(Boolean).map(safeDecode);

  if (segments.length === 1 && segments[0] === 'board') {
    return { kind: 'board', projectSlug: null };
  }
  if (segments.length === 1 && segments[0] === 'decision-desk') {
    return { kind: 'decision-desk' };
  }
  if (segments.length === 2 && segments[0] === 'decisions' && /^DEC-[A-Z0-9]+-[0-9]+$/i.test(segments[1])) {
    return { kind: 'decision-record', id: segments[1].toUpperCase() };
  }
  if (segments[0] === 'decisions' && segments.length <= 2) {
    const view = segments[1] ?? 'needs';
    if (isDecisionsView(view)) return { kind: 'decision-desk', view };
  }
  if (segments.length === 1 && segments[0] === 'feed') {
    return { kind: 'feed' };
  }
  if (segments.length === 1 && segments[0] === 'chat-history') {
    return { kind: 'chat-history' };
  }
  if (segments.length === 1 && (segments[0] === 'chat' || segments[0] === 'chats' || segments[0] === 'projects' || segments[0] === 'style-system'
    || segments[0] === 'insights' || segments[0] === 'wiki' || segments[0] === 'benchmark' || segments[0] === 'workspaces')) {
    return { kind: 'welcome', page: segments[0] };
  }
  if (segments.length === 1 && segments[0] === 'overview') {
    return { kind: 'welcome' };
  }
  if ((segments[0] === 'progress' || segments[0] === 'journal') && segments.length <= 2) {
    return segments[1] ? { kind: segments[0], projectSlug: segments[1] } : { kind: segments[0] };
  }
  if (isRunArea(segments[0]) && segments.length <= 2) {
    const area = segments[0];
    const view = segments[1] ?? RUN_AREA_VIEWS[area][0];
    if (isRunAreaView(area, view)) return { kind: 'welcome', page: area, view } as RunPageTab;
    return null;
  }
  if (segments.length === 1 && segments[0] === 'epics') {
    return { kind: 'workbenches', projectSlug: null, legacy: true };
  }
  if (segments.length === 1 && segments[0] === 'graph') {
    return { kind: 'graph', projectSlug: null, options: {} };
  }
  if (segments.length === 1 && segments[0] === 'workbenches') {
    return { kind: 'workbenches', projectSlug: null };
  }
  if (segments.length === 2 && segments[0] === 'workspace' && segments[1] === 'deployments') {
    return { kind: 'deployment-dashboard' };
  }
  if (segments[0] === 'workspace' && segments[1] === 'team' && segments.length <= 3) {
    const teamMemberId = segments[2] ?? null;
    const workspaceId = nonBlank(query.get('workspace'));
    const issueId = teamMemberId === 'magazine' && workspaceId ? nonBlank(query.get('issue')) : null;
    const reportId = teamMemberId ? nonBlank(query.get('report')) : null;
    const memberSection = teamMemberId && query.get('section') === 'notes' ? 'notes' as const : null;
    const tab = teamMemberId ? undefined : (['people', 'manage'] as const).find(name => name === query.get('tab'));
    const goalKey = teamMemberId?.startsWith('goals:') ? nonBlank(query.get('focus')) : null;
    const skillId = teamMemberId === 'skills' ? nonBlank(query.get('skill')) : null;
    return { kind: 'team', teamMemberId, ...(tab ? { tab } : {}), ...(goalKey ? { goalKey } : {}), ...(skillId ? { skillId } : {}), ...(reportId ? { reportId } : {}), ...(memberSection ? { memberSection } : {}), ...(workspaceId ? { workspaceId } : {}), ...(issueId ? { issueId } : {}) };
  }
  if (segments.length === 3 && segments[0] === 'goals' && segments[1] && segments[2]) {
    return { kind: 'goal', projectName: segments[1], goalKey: segments[2] };
  }
  if (segments.join('/') === 'workspace/operations/structure') return { kind: 'structure' };
  if (segments.length === 4 && segments[0] === 'projects' && segments[2] === 'operations' && segments[3] === 'structure')
    return { kind: 'structure', projectSlug: segments[1] };
  if (segments.length >= 3 && segments[0] === 'tasks' && segments[1]) {
    const pane = taskPaneFromPath(segments[2]);
    if (!pane || !isTaskPaneTail(segments[2], segments.slice(3))) return null;
    if (pane !== segments[2]) return { kind: 'task', reference: segments[1], pane, subTab: null, legacyView: true };
    return { kind: 'task', reference: segments[1], pane, subTab: null };
  }
  if (segments.length === 2 && segments[0] === 'tasks' && segments[1]) {
    const legacy = taskPaneForLegacyView(query.get('view'));
    return legacy
      ? { kind: 'task', reference: segments[1], ...legacy, legacyView: true }
      : { kind: 'task', reference: segments[1], pane: null, subTab: null };
  }
  // AGT-5022: the Users, Installation and Instructions pages, and the
  // prototype's address of Workspace settings; WorkspaceOverlaysService owns
  // the section and forwards the old overlay routes here.
  if (segments.length === 1 && Object.hasOwn(SETTINGS_PAGE_SECTIONS, segments[0])) {
    return { kind: 'workspace-settings', section: SETTINGS_PAGE_SECTIONS[segments[0]], detail: null };
  }
  if (path === '/installation/setup') {
    return { kind: 'workspace-settings', section: 'first-run', detail: null };
  }
  if (segments[0] === 'workspace' && segments[1] === 'settings') {
    if (segments.length === 2) {
      return { kind: 'workspace-settings', section: 'overview', detail: null };
    }
    if (segments.length === 3 && segments[2]) {
      return { kind: 'workspace-settings', section: segments[2], detail: null };
    }
    if (segments.length === 4 && segments[2] === 'tokens' && segments[3]) {
      return { kind: 'workspace-settings', section: 'tokens', detail: segments[3] };
    }
    return null;
  }
  if (segments[0] !== 'projects' || !segments[1]) return null;

  const projectSlug = segments[1];
  if (segments.length === 3 && segments[2] === 'board') {
    return { kind: 'board', projectSlug };
  }
  if (segments.length === 3 && segments[2] === 'epics') {
    return { kind: 'workbenches', projectSlug, legacy: true };
  }
  if (segments.length === 3 && segments[2] === 'graph') {
    return { kind: 'graph', projectSlug, options: readGraphOptions(query) };
  }
  if (segments.length === 3 && segments[2] === 'workbenches') {
    return { kind: 'workbenches', projectSlug };
  }
  if (segments.length === 6 && segments[2] === 'workbenches' && segments[4] === 'items') {
    const workbenchId = segments[3];
    const objectFocus = workbenchItemFocus(workbenchId, segments[5]);
    if (objectFocus)
      return { kind: 'workbench', projectSlug, workbenchId, objectFocus };
  }
  if (segments.length === 4 && segments[2] === 'workbenches' && segments[3]) {
    return { kind: 'workbench', projectSlug, workbenchId: segments[3] };
  }
  if (segments.length === 4 && segments[2] === 'releases' && segments[3]) {
    return { kind: 'hub', projectSlug, section: 'releases', page: null, folder: null };
  }
  if (segments.length <= 3 || (segments.length === 4 && segments[2] === 'settings')) {
    return {
      kind: 'hub',
      projectSlug,
      section: segments[2] === 'settings' && segments[3] ? 'settings/' + segments[3] : segments[2] || 'overview',
      page: nonBlank(query.get('page')),
      folder: nonBlank(query.get('folder')),
    };
  }
  return null;
}

/** Canonical hash path for an active editor tab. */
export function studioRouteForTab(
  tab: StudioTab,
  publicTaskReference: string | null = null,
  graphProjectId: string | null = null,
): string | null {
  switch (tab.kind) {
    case 'board':
      return tab.projectName === '__all__'
        ? '/board'
        : `/projects/${studioProjectSlug(tab.projectName)}/board`;
    case 'feed':
      return '/feed';
    case 'decision-record':
      return `/decisions/${tab.id}`;
    case 'decision-desk':
      if (!tab.view) return '/decision-desk';
      return tab.view === 'needs' ? '/decisions' : `/decisions/${tab.view}`;
    case 'magazine':
      return magazinePath(tab);
    case 'hub': {
      const base = `/projects/${studioProjectSlug(tab.projectName)}`;
      return !tab.section || tab.section === 'overview' ? base : `${base}/${tab.section.startsWith('settings/') ? tab.section : encodeURIComponent(tab.section)}`;
    }
    case 'workbench':
      return `/projects/${encodeURIComponent(tab.projectId || studioProjectSlug(tab.projectName))}/workbenches/${encodeURIComponent(tab.workbenchId)}${tab.objectFocus ? `/items/${encodeURIComponent(tab.objectFocus)}` : ''}`;
    case 'graph': {
      if (!tab.projectName) return '/graph';
      const query = graphQuery(tab.options).toString();
      return `/projects/${encodeURIComponent(graphProjectId ?? studioProjectSlug(tab.projectName))}/graph${query ? '?' + query : ''}`;
    }
    case 'workbenches':
      return tab.projectName
        ? `/projects/${studioProjectSlug(tab.projectName)}/workbenches`
        : '/workbenches';
    case 'task':
      return publicTaskReference ? `/tasks/${encodeURIComponent(publicTaskReference)}` : null;
    case 'workspace-settings':
      return null;
    case 'deployment-dashboard':
      return '/workspace/deployments';
    case 'team':
      return teamPath(tab);
    case 'goal':
      return goalPath(tab);
    case 'structure':
      return tab.projectName ? `/projects/${studioProjectSlug(tab.projectName)}/operations/structure` : '/workspace/operations/structure';
    case 'welcome':
      if (tab.page === 'progress' || tab.page === 'journal')
        return tab.projectName ? `/${tab.page}/${studioProjectSlug(tab.projectName)}` : `/${tab.page}`;
      if (tab.page === 'development' || tab.page === 'delivery' || tab.page === 'operations')
        return tab.view === RUN_AREA_VIEWS[tab.page][0] ? `/${tab.page}` : `/${tab.page}/${tab.view}`;
      return tab.page ? `/${tab.page}` : '/overview';
    default:
      return null;
  }
}

/** A Studio link for a scope list, the current article, or a cited revision. */
export function magazineHref(location: MagazineLocation, currentHash = ''): string {
  return withRouteSegment(currentHash, magazinePath(location));
}

/** Team route id of the Goals page for one project (display name, registry id or short code). */
export function goalsRoute(project: string): string { return `goals:${project}`; }

/** A Studio link to the page of one goal (AGT-5288). */
export function goalHref(tab: Omit<GoalTab, 'kind'>, currentHash = ''): string {
  return withRouteSegment(currentHash, goalPath(tab));
}

function goalPath({ projectName, goalKey }: Omit<GoalTab, 'kind'>): string {
  return `/goals/${encodeURIComponent(projectName)}/${encodeURIComponent(goalKey)}`;
}

export function teamHref(tab: TeamTab, currentHash = ''): string {
  return withRouteSegment(currentHash, teamPath(tab));
}

function teamPath({ teamMemberId, tab, workspaceId, issueId, goalKey, reportId, memberSection, skillId }: TeamTab): string {
  const base = teamMemberId ? `/workspace/team/${encodeURIComponent(teamMemberId)}` : '/workspace/team';
  const query = new URLSearchParams();
  if (!teamMemberId && tab) query.set('tab', tab);
  if (workspaceId) query.set('workspace', workspaceId);
  if (teamMemberId && reportId) query.set('report', reportId);
  if (teamMemberId && memberSection) query.set('section', memberSection);
  if (teamMemberId?.startsWith('goals:') && goalKey) query.set('focus', goalKey);
  if (teamMemberId === 'magazine' && workspaceId && issueId) query.set('issue', issueId);
  if (teamMemberId === 'skills' && skillId) query.set('skill', skillId);
  return query.size ? `${base}?${query}` : base;
}

function magazinePath({ scope, slug, revision, fromProjectHub, fromIssue }: MagazineLocation): string {
  const base = `/magazine/${encodeURIComponent(scope)}`;
  if (slug === undefined) return base;
  const articlePath = `${base}/${encodeURIComponent(slug)}`;
  const revisionPath = revision === undefined ? articlePath : `${articlePath}/${revision}`;
  if (fromIssue) {
    const query = new URLSearchParams({ workspace: fromIssue.workspaceId, issue: fromIssue.issueId });
    return `${revisionPath}?${query}`;
  }
  return fromProjectHub && scope.startsWith('project:') ? `${revisionPath}?from=project-hub` : revisionPath;
}

function parseMagazineRoute(path: string, query: URLSearchParams): StudioRoute | null {
  try {
    const [, , scope, slug, revision, ...rest] = path.split('/').map(decodeURIComponent);
    if (!scope?.trim() || scope === '.' || scope === '..' || rest.length) return null;
    if (slug === undefined) return { kind: 'magazine', scope };
    if (!slug.trim() || slug === '.' || slug === '..') return null;
    const workspaceId = nonBlank(query.get('workspace'));
    const issueId = nonBlank(query.get('issue'));
    const article = {
      kind: 'magazine' as const, scope, slug,
      ...(workspaceId && issueId ? { fromIssue: { workspaceId, issueId } }
        : scope.startsWith('project:') && query.get('from') === 'project-hub' ? { fromProjectHub: true as const } : {}),
    };
    if (revision === undefined) return article;
    const value = Number(revision);
    if (!/^[1-9][0-9]*$/.test(revision) || value > 2_147_483_647) return null;
    return { ...article, revision: value };
  } catch {
    return null;
  }
}

/**
 * Mirror an active Studio surface into the address bar.
 *
 * A user-visible surface transition gets its own history entry so Back and
 * Forward restore the previous editor surface. Cold boot and legacy URLs that
 * do not name a Studio surface are canonicalized in place. Route hydration
 * and popstate already carry the requested route, so they are naturally
 * no-ops and cannot create a duplicate history entry.
 *
 * Route-local query state already present on the same base path is retained,
 * so a later signal refresh cannot erase a Wiki page or Task tab selection.
 * Team and Magazine tabs own their route query and can change it directly.
 */
export function navigateStudioRoute(route: string): void {
  if (typeof window === 'undefined') return;
  const current = routeSegmentOf(window.location.hash);
  const tabOwnsQuery = route.startsWith('/workspace/team') || route.startsWith('/magazine/') || route.split('?', 1)[0].endsWith('/graph');
  if (!tabOwnsQuery && sameRouteBase(current, route)) return;
  const target = withRouteSegment(window.location.hash, route);
  if (target === window.location.hash) return;
  const method = current ? 'pushState' : 'replaceState';
  window.history[method](
    null,
    '',
    window.location.pathname + window.location.search + target,
  );
}

/** Replace the current route without adding a history entry (redirects). */
export function replaceStudioRoute(route: string): void {
  if (typeof window === 'undefined') return;
  const target = withRouteSegment(window.location.hash, route);
  if (target === window.location.hash) return;
  window.history.replaceState(null, '', window.location.pathname + window.location.search + target);
}

/**
 * Show another pane of the open task without a history entry (AGT-5021). The
 * history state stays, so the lane pager's position survives a pane switch,
 * and so does the route query of the same task (an evidence `focus`), except
 * the retired `view`. The Code pane keeps the file and line its address names,
 * and the Pictures pane its scene.
 */
export function replaceTaskPaneRoute(reference: string, pane: TaskDetailPane | null): void {
  if (typeof window === 'undefined') return;
  const current = routeSegmentOf(window.location.hash) ?? '';
  const place = paneTailOfTask(current, reference);
  if (place && (pane === null || pane === place.pane)) return;
  const query = new URLSearchParams(isTaskRouteOf(reference) ? current.split('?', 2)[1] ?? '' : '');
  for (const key of ['view', 'line', 'show', 'commit']) query.delete(key);
  const suffix = query.toString();
  const target = withRouteSegment(window.location.hash, taskPanePath(reference, pane) + (suffix ? `?${suffix}` : ''));
  if (target === window.location.hash) return;
  window.history.replaceState(window.history.state, '', window.location.pathname + window.location.search + target);
}

/** True when the address shows this task, on any pane (AGT-5021). */
export function isTaskRouteOf(reference: string): boolean {
  if (typeof window === 'undefined') return false;
  const route = parseStudioRoute(window.location.hash);
  return route?.kind === 'task' && route.reference.toLowerCase() === reference.toLowerCase();
}

/** Replace only the query carried by the current canonical route. */
export function replaceStudioRouteQuery(
  updates: Readonly<Record<string, string | null>>,
): void {
  if (typeof window === 'undefined') return;
  const current = routeSegmentOf(window.location.hash);
  if (!current) return;
  const queryIndex = current.indexOf('?');
  const path = queryIndex >= 0 ? current.slice(0, queryIndex) : current;
  const query = new URLSearchParams(queryIndex >= 0 ? current.slice(queryIndex + 1) : '');
  for (const [key, value] of Object.entries(updates)) {
    if (value == null || value === '') query.delete(key);
    else query.set(key, value);
  }
  const suffix = query.toString();
  const next = suffix ? `${path}?${suffix}` : path;
  const target = withRouteSegment(window.location.hash, next);
  if (target === window.location.hash) return;
  window.history.replaceState(
    window.history.state,
    '',
    window.location.pathname + window.location.search + target,
  );
}

function sameRouteBase(current: string | null, target: string): boolean {
  if (!current) return false;
  return current.split('?', 1)[0] === target.split('?', 1)[0];
}

function safeDecode(value: string): string {
  try {
    return decodeURIComponent(value);
  } catch {
    return value;
  }
}

function nonBlank(value: string | null): string | null {
  return value?.trim() ? value : null;
}

function isDecisionsView(value: string): value is DecisionsView {
  return (DECISIONS_VIEWS as readonly string[]).includes(value);
}
