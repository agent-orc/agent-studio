import { workbenchItemFocus } from '../../../core/navigation/graph-route-options';
import { routeSegmentOf, withRouteSegment } from '../../../core/navigation/url-hash.util';
import {
  DEFAULT_PROJECT_RAIL_KEY,
  isProjectRailKey,
  type ProjectRailKey,
  resolveProjectSection,
  toProjectSlug,
} from '../components/project-shell/project-shell.config';

export interface ProjectHubRouteProject {
  /** Immutable registry identity, for example `PROJ-002`. */
  id: string;
  displayName: string;
}

export interface ProjectHubRouteTarget {
  project: ProjectHubRouteProject;
  section: ProjectRailKey | 'workbenches';
  /** Name-derived routes remain readable, but writers always emit the id. */
  legacySlug: boolean;
  /** Rail-owned query such as the Wiki's `?page=` target. */
  query: string;
  /** Exact Dossier detail when the route extends the workbenches rail. */
  workbenchId: string | null;
  objectFocus?: string;
  /**
   * Retired section (`deployment`, `pipeline`, `observability`) or a path form
   * such as `/releases/<version>`; writers emit the canonical route.
   */
  legacySection?: true;
}

const PROJECTS_PREFIX = '/projects/';
const RETIRED_SECTIONS: ReadonlySet<string> = new Set(['test-quality', 'test-runs', 'deployment', 'pipeline', 'observability', 'settings-defaults', 'settings-overrides']);

/** Deploy-owned query that keeps the Run steps view in the route. */
export const DEPLOY_STEPS_QUERY = '?view=steps';

export function isDeployStepsQuery(query: string): boolean {
  return new URLSearchParams(query.startsWith('?') ? query.slice(1) : query).get('view') === 'steps';
}

/** Canonical route segment for a Project Hub rail. */
export function projectHubRoute(projectId: string, section: ProjectRailKey): string {
  const id = encodeURIComponent(projectId.trim().toUpperCase());
  return `${PROJECTS_PREFIX}${id}`
    + (section === DEFAULT_PROJECT_RAIL_KEY ? '' : `/${section}`);
}

/**
 * Resolve a Project Hub hash through immutable registry ids. The former
 * display-name slug remains an input-only compatibility alias so bookmarks
 * created before the stable-id contract continue to work.
 */
export function parseProjectHubRoute(
  hash: string,
  projects: readonly ProjectHubRouteProject[],
): ProjectHubRouteTarget | null {
  const route = routeSegmentOf(hash);
  if (!route?.startsWith(PROJECTS_PREFIX)) return null;

  const queryIndex = route.indexOf('?');
  const path = queryIndex >= 0 ? route.slice(0, queryIndex) : route;
  const query = queryIndex >= 0 ? route.slice(queryIndex) : '';
  const parts = path.slice(PROJECTS_PREFIX.length).split('/');
  const embedded = parts.length === 5 && parts[1] === 'workbenches' && parts[3] === 'items';
  if (!parts[0] || (!embedded && parts.length > 3)) return null;

  let reference: string;
  try {
    reference = decodeURIComponent(parts[0]);
  } catch {
    return null;
  }

  const byId = projects.find(project => project.id.toLowerCase() === reference.toLowerCase());
  const project = byId
    ?? projects.find(candidate => toProjectSlug(candidate.displayName) === reference.toLowerCase());
  if (!project) return null;

  // `/releases/<version>` is the readable form of `/releases?version=<version>` (AGT-4788).
  if (parts.length === 3 && parts[1] === 'releases') {
    const version = safeDecode(parts[2]);
    if (!version) return null;
    const params = new URLSearchParams(query.startsWith('?') ? query.slice(1) : query);
    params.set('version', version);
    return { project, section: 'releases', legacySlug: byId == null, query: `?${params}`, workbenchId: null, legacySection: true };
  }
  if (parts[1] === 'settings' && parts.length === 3) {
    const section = 'settings/' + parts[2];
    if (!isProjectRailKey(section)) return null;
    return { project, section, legacySlug: byId == null, query, workbenchId: null };
  }
  if (parts.length === 3 && (parts[1] !== 'workbenches' || !parts[2])) return null;
  const workbenchId = parts.length >= 3 ? safeDecode(parts[2]) : null;
  if (parts.length >= 3 && !workbenchId) return null;
  const objectFocus = embedded && workbenchId ? workbenchItemFocus(workbenchId, safeDecode(parts[4])) : undefined;
  if (embedded && !objectFocus) return null;
  // Retired Deployment, Pipeline, and Observability bookmarks land on the
  // Deploy and Operations areas; Pipeline opens Deploy on its Run steps view.
  const requested = parts[1] || DEFAULT_PROJECT_RAIL_KEY;
  const retired = RETIRED_SECTIONS.has(requested) ? resolveProjectSection(requested) : null;
  const rawSection = retired?.rail ?? requested;
  if (rawSection !== 'workbenches' && !isProjectRailKey(rawSection)) return null;
  return {
    project,
    section: rawSection,
    legacySlug: byId == null,
    query: retired?.rail === 'builds-tests' ? query : retired ? (retired.deployView === 'steps' ? DEPLOY_STEPS_QUERY : '') : query,
    workbenchId,
    ...(objectFocus ? { objectFocus } : {}),
    ...(retired ? { legacySection: true as const } : {}),
  };
}

function safeDecode(value: string): string {
  try { return decodeURIComponent(value); } catch { return ''; }
}

/** Replace only the hash route, retaining filters and other hash segments. */
export function withProjectHubRoute(
  currentHash: string,
  projectId: string,
  section: ProjectRailKey,
  query = '',
): string {
  return withRouteSegment(currentHash, `${projectHubRoute(projectId, section)}${query}`);
}

export function isProjectHubRoute(hash: string): boolean {
  return routeSegmentOf(hash)?.startsWith(PROJECTS_PREFIX) ?? false;
}
