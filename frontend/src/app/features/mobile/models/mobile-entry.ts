import { parseStudioRoute, type StudioRoute } from '../../../core/navigation/studio-route';
import { routePathOf, routeSegmentOf } from '../../../core/navigation/url-hash.util';
import { MOBILE_DEFAULT_PAGE, mobileRoutePath, parseMobileRoute, type MobileRoute } from './mobile-route';

/** What a phone opens for an address: the start page, the phone page of the same thing, or the address as it is. */
export type PhoneEntry = 'phone-start' | 'phone-page' | 'keep';

/**
 * What a phone opens for each kind of Studio address. A new kind fails the
 * type check here until somebody decides. A link to one thing keeps or
 * translates its address; everything else opens the start page.
 */
export const PHONE_ENTRY = {
  'board': 'phone-start',
  'feed': 'phone-start',
  'decision-desk': 'phone-start',
  'decision-record': 'keep',
  /** One article; {@link namesOneThing} sends the list of a scope to the start page. */
  'magazine': 'keep',
  'chat-history': 'phone-start',
  'welcome': 'phone-start',
  'hub': 'phone-start',
  'graph': 'phone-start',
  'workbenches': 'phone-start',
  'workbench': 'phone-page',
  'task': 'phone-page',
  /** A request that waits for an approval has its address here; {@link namesOneThing} keeps it. */
  'workspace-settings': 'phone-start',
  'deployment-dashboard': 'phone-start',
  'structure': 'phone-start',
  'progress': 'phone-start',
  'journal': 'phone-page',
  'team': 'phone-start',
  'goal': 'phone-page',
} as const satisfies Record<StudioRoute['kind'], PhoneEntry>;

type PhonePageKind = {
  [K in keyof typeof PHONE_ENTRY]: (typeof PHONE_ENTRY)[K] extends 'phone-page' ? K : never
}[keyof typeof PHONE_ENTRY];
type PhonePageRoute = Extract<StudioRoute, { kind: PhonePageKind }>;

/** The phone page of a kind the table calls `phone-page`. */
function phonePage(route: PhonePageRoute): MobileRoute {
  switch (route.kind) {
    case 'workbench': return { page: 'read', subPath: [route.projectSlug, route.workbenchId] };
    case 'task': return { page: 'card', subPath: [route.reference] };
    case 'journal': return { page: 'journal', subPath: [] };
    case 'goal': return { page: 'team', subPath: ['goal', route.projectName, route.goalKey] };
  }
}

/** Addresses outside the Studio routes: a sub-app and the confirmation of a sign-in in the terminal. */
const OWN_ADDRESSES = ['apps', 'terminal-sign-in'];
/** Where GitHub returns the browser; the app continues that sign-in there. */
const SIGN_IN_RETURN_PATH = 'github-app/callback';
/** Parameters of the settings address that name a request or the section where a step is confirmed. */
const APPROVAL_PARAMETERS = ['approval', 'batch', 'enrollmentRequest', 'section'];

const PHONE_SHORT_SIDE_PX = 600;

/** Facts about the device the Studio opens on. */
export interface DeviceFacts {
  /** `(pointer: coarse)` matches. */
  readonly coarsePointer: boolean;
  /** The screen, not the window: a narrow desktop window is no phone, and turning a phone changes nothing. */
  readonly screenWidth: number;
  readonly screenHeight: number;
}

export function isPhone(device: DeviceFacts): boolean {
  return device.coarsePointer && Math.min(device.screenWidth, device.screenHeight) < PHONE_SHORT_SIDE_PX;
}

/** The address the Studio opens with. */
export interface EntryAddress {
  /** Path below the address the Studio is served from, without a leading slash; empty for the Studio itself. */
  readonly path: string;
  readonly search: string;
  readonly hash: string;
}

/** The path of an address below the base path of the Studio. */
export function pathBelow(pathname: string, basePath: string): string {
  return pathname.startsWith(basePath) ? pathname.slice(basePath.length) : pathname.replace(/^\//, '');
}

/** The phone route the short address `/m` or `/m/<page>` names, or null for another path. */
export function shortAddressRoute(path: string): MobileRoute | null {
  // "&" separates the segments of a hash, but is an ordinary character of a path.
  return parseMobileRoute('#/' + path.replaceAll('&', '%26'));
}

/**
 * The phone route a phone opens instead of the address, or null to keep it: a
 * link to one thing, or an address of the phone view.
 */
export function phoneEntryRoute(address: EntryAddress): string | null {
  const segment = routePathOf(address.hash)?.split('/').filter(Boolean)[0];
  if (segment === 'm' || OWN_ADDRESSES.includes(segment ?? '') || address.path === SIGN_IN_RETURN_PATH) return null;
  const query = new URLSearchParams(address.search);
  // The older card links, and the receipt of one decision.
  if (segment === undefined && ['task', 'job'].some(name => query.get(name)?.trim())) return null;
  const route = parseStudioRoute(address.hash);
  if (route?.kind === 'decision-desk' && query.get('decisionReceipt') && query.get('decisionProject')) return null;
  const start = mobileRoutePath({ page: MOBILE_DEFAULT_PAGE, subPath: [] });
  if (route === null) return start;
  const entry: PhoneEntry = namesOneThing(route, address.hash) ?? PHONE_ENTRY[route.kind];
  if (entry === 'keep') return null;
  return hasPhonePage(route) ? mobileRoutePath(phonePage(route)) : start;
}

/** The address as a link of the phone view: a card opens its phone page, everything else stays. */
export function phoneAddress(hash: string): string {
  const route = parseStudioRoute(hash);
  return route?.kind === 'task' ? '#' + mobileRoutePath(phonePage(route)) : hash;
}

/** Two kinds hold a list as well as one thing; the address says which. */
function namesOneThing(route: StudioRoute, hash: string): PhoneEntry | null {
  if (route.kind === 'magazine') return route.slug === undefined ? 'phone-start' : 'keep';
  if (route.kind !== 'workspace-settings') return null;
  const parameters = new URLSearchParams(routeSegmentOf(hash)?.split('?')[1]);
  return APPROVAL_PARAMETERS.some(name => parameters.get(name)) ? 'keep' : null;
}

function hasPhonePage(route: StudioRoute): route is PhonePageRoute {
  return PHONE_ENTRY[route.kind] === 'phone-page';
}
