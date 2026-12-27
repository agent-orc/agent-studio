import { decodeRoutePart, routePathOf } from '../../../core/navigation/url-hash.util';
import { findSubApp } from '../sub-app.registry';

/** One address of a sub-app: `#/apps/<id>` with an optional sub-path, whose segments are decoded. */
export interface SubAppRoute {
  readonly id: string;
  readonly subPath: readonly string[];
}

/**
 * The sub-app route the hash names, null when it names another surface, or
 * `unknown` for an `#/apps` address without a registered sub-app.
 */
export function parseSubAppRoute(hash: string): SubAppRoute | 'unknown' | null {
  const segments = (routePathOf(hash) ?? '').split('/').filter(Boolean);
  if (segments[0] !== 'apps') return null;
  const app = findSubApp(segments[1]);
  return app ? { id: app.id, subPath: segments.slice(2).map(decodeRoutePart) } : 'unknown';
}

/** The canonical route path, `/apps/<id>[/<segment>...]`. */
export function subAppRoutePath(route: SubAppRoute): string {
  return ['', 'apps', route.id, ...route.subPath.map(encodeURIComponent)].join('/');
}

/** The parts of a location that can name what to open. */
export interface VisitAddress {
  readonly pathname: string;
  readonly search: string;
  readonly hash: string;
  /** Path the Studio is served from, `/` in every normal installation. */
  readonly basePath: string;
}

/**
 * True when a visit names what it wants to open: a hash route or a shared
 * filter, a query such as the older `?task=` links or an invitation, or a path
 * of its own such as the return from GitHub.
 */
export function visitHasAddress(visit: VisitAddress): boolean {
  return visit.hash.replace(/^#/, '') !== '' || visit.search.replace(/^\?/, '') !== '' || visit.pathname !== visit.basePath;
}
