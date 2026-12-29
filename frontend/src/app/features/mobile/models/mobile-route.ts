import { decodeRoutePart, routePathOf, withRouteSegment } from '../../../core/navigation/url-hash.util';
import { isBriefStage } from './brief-stage';

/**
 * The pages of the phone view. `project` (one project) and `server` (one server) stand below Projects,
 * `now` (Operations), `journal`, `listen` (the daily update) and `talk` (a conversation) below Today; they have
 * no tab, nor has `card`, which always names one card: `#/m/card/<key>` (AGT-5587).
 */
const MOBILE_PAGE_IDS = ['today', 'decide', 'projects', 'project', 'server', 'read', 'team', 'now', 'journal', 'listen', 'talk', 'card'] as const;
export type MobilePageId = typeof MOBILE_PAGE_IDS[number];

/** The page `#/m` leads to. */
export const MOBILE_DEFAULT_PAGE: MobilePageId = 'today';

/**
 * One address of the phone view: `#/m/<page>` with an optional sub-path, for
 * example `#/m/read/<project>/<document>`. The sub-path segments are decoded.
 */
export interface MobileRoute {
  readonly page: MobilePageId;
  readonly subPath: readonly string[];
}

/** The list of all servers, `#/m/projects/servers`. */
export const SERVERS_ROUTE: MobileRoute = { page: 'projects', subPath: ['servers'] };

/** The second tab of the Team page, `#/m/team/goals`. */
export const TEAM_GOALS_TAB = 'goals';

/** Whether the route shows a page below another one. A tab of a page has its own address, but is no sub-page. */
export function isSubPath({ page, subPath }: MobileRoute): boolean {
  if (page === 'projects' && subPath[0] === SERVERS_ROUTE.subPath[0]) return false;
  return subPath.length > 0 && !(page === 'team' && subPath.length === 1 && subPath[0] === TEAM_GOALS_TAB);
}

function isMobilePage(value: string | undefined): value is MobilePageId {
  return (MOBILE_PAGE_IDS as readonly string[]).includes(value ?? '');
}

/**
 * The phone route the hash names, or null when it names another surface.
 * `#/m` and an unknown page both resolve to the default page; the caller
 * rewrites the address to {@link mobileRoutePath} of the result.
 */
export function parseMobileRoute(hash: string): MobileRoute | null {
  const path = routePathOf(hash);
  if (path === null) return null;
  const segments = path.split('/').filter(Boolean);
  if (segments[0] !== 'm') return null;
  const page = segments[1];
  if (!isMobilePage(page) || page === 'card' && !segments[2]) return { page: MOBILE_DEFAULT_PAGE, subPath: [] };
  return withKnownStage({ page, subPath: segments.slice(2).map(decodeRoutePart) });
}

/**
 * The addresses of projects end with a stage or before it, and `projects/servers` shows the servers. An unknown
 * one opens the page above it; "project" and "server" without a name open the list.
 */
function withKnownStage({ page, subPath }: MobileRoute): MobileRoute {
  if (page === 'project' && !subPath[0]) return { page: 'projects', subPath: [] };
  if (page === 'server') return subPath[0] ? { page, subPath: subPath.slice(0, 1) } : SERVERS_ROUTE;
  if (page === 'projects' && subPath[0] === SERVERS_ROUTE.subPath[0]) return SERVERS_ROUTE;
  if (page !== 'projects' && page !== 'project') return { page, subPath };
  const before = page === 'project' ? 1 : 0;
  return { page, subPath: subPath.slice(0, isBriefStage(subPath[before]) ? before + 1 : before) };
}

/** The canonical route path of a phone route, `/m/<page>[/<segment>...]`. */
export function mobileRoutePath(route: MobileRoute): string {
  return ['', 'm', route.page, ...route.subPath.map(encodeURIComponent)].join('/');
}

/**
 * The page above a sub-page: one segment up, or `target` for an address whose
 * middle has no page. A card has no list above it, so it leads to the start
 * page. Null for a page of the navigation bar, also for its half with the servers.
 */
export function parentRoute(route: MobileRoute, target?: readonly string[]): MobileRoute | null {
  if (route.page === 'card') return { page: MOBILE_DEFAULT_PAGE, subPath: [] };
  if (route.page === 'server') return SERVERS_ROUTE;
  if (route.page === 'project' && route.subPath.length === 1) return { page: 'projects', subPath: [] };
  if (isSubPath(route)) return { page: route.page, subPath: target ?? route.subPath.slice(0, -1) };
  return route.page === 'now' || route.page === 'journal' || route.page === 'listen' || route.page === 'talk' ? { page: 'today', subPath: [] } : null;
}

/** True when the hash's route path differs from the canonical path of the route it names. */
export function needsCanonicalMobilePath(hash: string, route: MobileRoute): boolean {
  return routePathOf(hash) !== mobileRoutePath(route);
}

/** Hash with the route segment replaced, keeping independent segments such as board filters. */
export function hashWithRoute(hash: string, path: string | null): string {
  return withRouteSegment(hash, path);
}
