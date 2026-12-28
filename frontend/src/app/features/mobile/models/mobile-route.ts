import { decodeRoutePart, routePathOf, withRouteSegment } from '../../../core/navigation/url-hash.util';

/** The pages of the navigation bar, in their order. */
const MOBILE_TAB_IDS = ['decide', 'read', 'team', 'now'] as const;
export type MobileTabId = typeof MOBILE_TAB_IDS[number];
/** `card` has no tab and always names one card: `#/m/card/<key>` (AGT-5587). */
const MOBILE_PAGE_IDS = [...MOBILE_TAB_IDS, 'card'] as const;
export type MobilePageId = typeof MOBILE_PAGE_IDS[number];

/** The page `#/m` leads to. */
export const MOBILE_DEFAULT_PAGE: MobilePageId = 'decide';

/**
 * One address of the phone view: `#/m/<page>` with an optional sub-path, for
 * example `#/m/read/<project>/<document>`. The sub-path segments are decoded.
 */
export interface MobileRoute {
  readonly page: MobilePageId;
  readonly subPath: readonly string[];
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
  return { page, subPath: segments.slice(2).map(decodeRoutePart) };
}

/** The canonical route path of a phone route, `/m/<page>[/<segment>...]`. */
export function mobileRoutePath(route: MobileRoute): string {
  return ['', 'm', route.page, ...route.subPath.map(encodeURIComponent)].join('/');
}

/** True when the hash's route path differs from the canonical path of the route it names. */
export function needsCanonicalMobilePath(hash: string, route: MobileRoute): boolean {
  return routePathOf(hash) !== mobileRoutePath(route);
}

/** Hash with the route segment replaced, keeping independent segments such as board filters. */
export function hashWithRoute(hash: string, path: string | null): string {
  return withRouteSegment(hash, path);
}
