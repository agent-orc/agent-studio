import { routeSegmentOf, withRouteSegment } from '../../../core/navigation/url-hash.util';

/** The four pages of the phone view, in the order of the navigation bar. */
const MOBILE_PAGE_IDS = ['decide', 'read', 'team', 'now'] as const;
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

function safeDecode(segment: string): string {
  try { return decodeURIComponent(segment); } catch { return segment; }
}

/** Path of the hash route without its query, or null when the hash names no route. */
function routePath(hash: string): string | null {
  const route = routeSegmentOf(hash);
  return route === null ? null : route.split('?', 1)[0];
}

/**
 * The phone route the hash names, or null when it names another surface.
 * `#/m` and an unknown page both resolve to the default page; the caller
 * rewrites the address to {@link mobileRoutePath} of the result.
 */
export function parseMobileRoute(hash: string): MobileRoute | null {
  const path = routePath(hash);
  if (path === null) return null;
  const segments = path.split('/').filter(Boolean);
  if (segments[0] !== 'm') return null;
  const page = segments[1];
  if (!isMobilePage(page)) return { page: MOBILE_DEFAULT_PAGE, subPath: [] };
  return { page, subPath: segments.slice(2).map(safeDecode) };
}

/** The canonical route path of a phone route, `/m/<page>[/<segment>...]`. */
export function mobileRoutePath(route: MobileRoute): string {
  return ['', 'm', route.page, ...route.subPath.map(encodeURIComponent)].join('/');
}

/** True when the hash's route path differs from the canonical path of the route it names. */
export function needsCanonicalMobilePath(hash: string, route: MobileRoute): boolean {
  return routePath(hash) !== mobileRoutePath(route);
}

/** Hash with the route segment replaced, keeping independent segments such as board filters. */
export function hashWithRoute(hash: string, path: string | null): string {
  return withRouteSegment(hash, path);
}

/** Facts the entry rule reads when the Studio opens. */
export interface MobileEntryFacts {
  readonly hash: string;
  /** `(pointer: coarse)` matches. */
  readonly coarsePointer: boolean;
  /** The viewport is narrower than 768 px. */
  readonly narrow: boolean;
  /** The person chose "Open the full Studio" on this device. */
  readonly fullStudioChosen: boolean;
}

/**
 * Entry rule: a touch device below 768 px that opens the Studio without a hash
 * route lands on the Decide page, unless the person chose the full Studio on
 * this device. Returns the route path to open, or null to keep the address.
 */
export function mobileEntryRoute(facts: MobileEntryFacts): string | null {
  if (routeSegmentOf(facts.hash) !== null) return null;
  if (!facts.coarsePointer || !facts.narrow || facts.fullStudioChosen) return null;
  return mobileRoutePath({ page: MOBILE_DEFAULT_PAGE, subPath: [] });
}
