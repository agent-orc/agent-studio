import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { routeSegmentOf } from '../../../core/navigation/url-hash.util';
import { SubAppRouteService } from '../../sub-apps';
import { isPhone, pathBelow, phoneEntryRoute, shortAddressRoute, type EntryAddress } from '../models/mobile-entry';
import {
  MOBILE_DEFAULT_PAGE, hashWithRoute, mobileRoutePath, needsCanonicalMobilePath, parseMobileRoute, type MobilePageId, type MobileRoute,
} from '../models/mobile-route';

/**
 * Set in the session storage while this browser tab shows the full Studio; the
 * entry rule then keeps the desktop. Earlier versions kept the same key in the
 * local storage for ever.
 */
export const MOBILE_FULL_STUDIO_KEY = 'atp.studio.mobile.full-studio';

interface MobileHistoryState {
  /** Route path of the entry this one was pushed from, so the in-app back can return to it. */
  readonly mobileFrom?: string;
}

function readFullStudioChoice(): boolean {
  try { return sessionStorage.getItem(MOBILE_FULL_STUDIO_KEY) === '1'; } catch { return false; }
}

function writeFullStudioChoice(chosen: boolean): void {
  try {
    if (chosen) sessionStorage.setItem(MOBILE_FULL_STUDIO_KEY, '1');
    else sessionStorage.removeItem(MOBILE_FULL_STUDIO_KEY);
  } catch { /* Storage blocked: the choice lasts until the next page load. */ }
}

function forgetOldChoice(): void {
  try { localStorage.removeItem(MOBILE_FULL_STUDIO_KEY); } catch { /* Storage blocked: there is no old choice. */ }
}

function basePath(): string {
  return new URL(document.baseURI).pathname;
}

function currentAddress(): EntryAddress {
  const { pathname, search, hash } = window.location;
  return { path: pathBelow(pathname, basePath()), search, hash };
}

function onPhone(): boolean {
  return isPhone({
    coarsePointer: typeof window.matchMedia === 'function' && window.matchMedia('(pointer: coarse)').matches,
    screenWidth: window.screen.width, screenHeight: window.screen.height,
  });
}

/** The phone route this device opens instead of an address, or null to keep the address. */
function entryRoute(address: EntryAddress): string | null {
  return onPhone() && !readFullStudioChoice() ? phoneEntryRoute(address) : null;
}

/** What this device opens without an address, null for the desktop; leaving a sub-app that was opened at start uses it. */
export function mobileHomeRoute(): string | null {
  return entryRoute({ path: '', search: '', hash: '' });
}

function sameRoute(a: MobileRoute | null, b: MobileRoute | null): boolean {
  if (a === null || b === null) return a === b;
  return mobileRoutePath(a) === mobileRoutePath(b);
}

/**
 * Whether the phone view is active, and which page and sub-path it shows,
 * read from the hash (`#/m/<page>/<sub-path>`). It exists before the app root,
 * so the short address `/m` and the entry rule are applied before the desktop
 * reads the address or sends a request.
 */
@Injectable({ providedIn: 'root' })
export class MobileRouteService {
  private readonly state = signal<MobileRoute | null>(null, { equal: sameRoute });
  readonly route = this.state.asReadonly();
  private readonly outside = signal(true);
  /** The browser opened this address and not the app: a push message, a link, a start or Back. */
  readonly openedOutside = this.outside.asReadonly();
  /** True while the address names the phone view; the desktop shell stays unmounted then. */
  readonly active = computed(() => this.state() !== null);
  readonly page = computed(() => this.state()?.page ?? null);
  readonly subPath = computed<readonly string[]>(() => this.state()?.subPath ?? []);

  /** The full Studio was open since this page loaded, so its history entries stay reachable. */
  private studioShown = false;

  constructor() {
    // The choice "Open at start on this device" of a sub-app comes before the phone rule.
    const subApps = inject(SubAppRouteService);
    const noteStudio = () => { if (!this.active() && !subApps.active()) this.studioShown = true; };
    forgetOldChoice();
    this.applyShortAddress();
    this.applyEntryRule();
    this.sync();
    noteStudio();
    this.outside.set(true);
    const follow = () => {
      // A saved address opened over the phone view changes only the hash; the page does not load again.
      if (this.active() && !this.studioShown) this.applyEntryRule();
      // A sheet that closes goes back in history and keeps the address.
      if (!sameRoute(parseMobileRoute(window.location.hash), this.state())) this.outside.set(true);
      this.sync();
      noteStudio();
    };
    window.addEventListener('popstate', follow);
    window.addEventListener('hashchange', follow);
    const followLink = (event: MouseEvent) => this.followLink(event);
    document.addEventListener('click', followLink);
    inject(DestroyRef).onDestroy(() => {
      window.removeEventListener('popstate', follow);
      window.removeEventListener('hashchange', follow);
      document.removeEventListener('click', followLink);
    });
  }

  /**
   * Show a page, or a sub-path of it, as a new history entry. `replace` takes
   * the entry a sheet pushed, so Back returns to the page below the sheet.
   */
  open(page: MobilePageId, subPath: readonly string[] = [], replace = false): void {
    const route: MobileRoute = { page, subPath };
    if (sameRoute(route, this.state())) return;
    const from = this.state();
    const state: MobileHistoryState = from ? { mobileFrom: mobileRoutePath(from) } : {};
    this.write(mobileRoutePath(route), replace ? 'replaceState' : 'pushState', state);
  }

  /** Show another sub-path in place of the current one, so Back still leads to where this one was opened. */
  replace(page: MobilePageId, subPath: readonly string[]): void {
    this.write(mobileRoutePath({ page, subPath }), 'replaceState', window.history.state);
  }

  /**
   * The in-app back button of a sub-page: return to the parent path, by default
   * one segment up. When the
   * parent is the entry before this one, go back in history so the browser
   * Back button does not return to the sub-page; otherwise replace the address.
   * `target` names a parent further up, for an address whose middle has no page.
   */
  up(target?: readonly string[]): void {
    const route = this.state();
    if (!route || route.subPath.length === 0) return;
    const parent = mobileRoutePath({ page: route.page, subPath: target ?? route.subPath.slice(0, -1) });
    const from = (window.history.state as MobileHistoryState | null)?.mobileFrom;
    // A card page is no parent, but it is where the person came from.
    if (from === parent || (from && parseMobileRoute('#' + from)?.page === 'card')) window.history.back();
    else this.write(parent, 'replaceState', {});
  }

  /** The in-app back button of a page that other pages link to: where it was opened, else the start page. */
  back(): void {
    if ((window.history.state as MobileHistoryState | null)?.mobileFrom) window.history.back();
    else this.write(mobileRoutePath({ page: MOBILE_DEFAULT_PAGE, subPath: [] }), 'replaceState', {});
  }

  /** Open the phone view from the desktop; an explicit choice ends the full Studio of this tab. */
  enter(): void {
    writeFullStudioChoice(false);
    if (this.state()) return;
    this.write(mobileRoutePath({ page: MOBILE_DEFAULT_PAGE, subPath: [] }), 'pushState', {});
  }

  /**
   * "Open the full Studio": keep the choice for this browser tab and leave the
   * phone route, so the desktop starts as it does for `/`. `replace` replaces
   * the current entry instead of adding one, for an entry a sheet pushed.
   */
  leave(replace = false): void {
    writeFullStudioChoice(true);
    this.studioShown = true;
    this.write(null, replace ? 'replaceState' : 'pushState', {});
  }

  /** Open one page of the full Studio from the phone view, for example `#/tasks/<key>`. */
  openStudio(hash: string, replace = false): void {
    this.allowStudio(hash);
    if (replace) window.location.replace(hash);
    else window.location.assign(hash);
  }

  /**
   * A plain link inside the phone view. One to another phone page goes through
   * {@link open}, so Back knows the way; one to a page of the full Studio opens
   * it, and the browser follows that link itself.
   */
  private followLink(event: MouseEvent): void {
    if (!this.active() || event.defaultPrevented || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    const link = event.target instanceof Element ? event.target.closest<HTMLAnchorElement>('a[href]') : null;
    if (!link || (link.target && link.target !== '_self')) return;
    // A query in the address, as after "/m?lang=en", makes the same link load the page again.
    if (link.origin !== window.location.origin || link.pathname !== basePath() || routeSegmentOf(link.hash) === null) return;
    const phone = parseMobileRoute(link.hash);
    if (!phone) {
      this.allowStudio(link.hash);
      return;
    }
    event.preventDefault();
    this.open(phone.page, phone.subPath);
  }

  /** A page the entry rule would replace stays open in this tab, also after a reload. */
  private allowStudio(hash: string): void {
    if (phoneEntryRoute({ path: '', search: '', hash }) === null) return;
    writeFullStudioChoice(true);
    this.studioShown = true;
  }

  /** `/m` and `/m/<page>` open the phone view on every device and become `/#/m/<page>`. */
  private applyShortAddress(): void {
    const short = shortAddressRoute(currentAddress().path);
    if (!short) return;
    const { search, hash } = window.location;
    const route = parseMobileRoute(hash) ?? short;
    window.history.replaceState(window.history.state, '', basePath() + search + hashWithRoute(hash, mobileRoutePath(route)));
  }

  private applyEntryRule(): void {
    const path = entryRoute(currentAddress());
    if (path) window.history.replaceState(window.history.state, '', this.url(path));
  }

  private sync(): void {
    const route = parseMobileRoute(window.location.hash);
    if (route && needsCanonicalMobilePath(window.location.hash, route)) {
      window.history.replaceState(window.history.state, '', this.url(mobileRoutePath(route)));
    }
    this.state.set(route);
  }

  private write(path: string | null, method: 'pushState' | 'replaceState', state: unknown): void {
    window.history[method](state, '', this.url(path));
    this.outside.set(false);
    this.sync();
  }

  private url(path: string | null): string {
    return window.location.pathname + window.location.search + hashWithRoute(window.location.hash, path);
  }
}
