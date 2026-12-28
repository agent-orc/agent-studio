import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import {
  MOBILE_DEFAULT_PAGE, hashWithRoute, mobileEntryRoute, mobileRoutePath, needsCanonicalMobilePath, parseMobileRoute,
  type MobilePageId, type MobileRoute,
} from '../models/mobile-route';

/** Set when the person chose "Open the full Studio"; the entry rule then keeps the desktop. */
export const MOBILE_FULL_STUDIO_KEY = 'atp.studio.mobile.full-studio';
/** The entry rule's media facts: a touch pointer and a viewport below 768 px. */
const COARSE_POINTER_QUERY = '(pointer: coarse)';
const NARROW_QUERY = '(max-width: 767.98px)';

function matches(query: string): boolean {
  return typeof window.matchMedia === 'function' && window.matchMedia(query).matches;
}

interface MobileHistoryState {
  /** Route path of the entry this one was pushed from, so the in-app back can return to it. */
  readonly mobileFrom?: string;
}

function readFullStudioChoice(): boolean {
  try { return localStorage.getItem(MOBILE_FULL_STUDIO_KEY) === '1'; } catch { return false; }
}

function writeFullStudioChoice(chosen: boolean): void {
  try {
    if (chosen) localStorage.setItem(MOBILE_FULL_STUDIO_KEY, '1');
    else localStorage.removeItem(MOBILE_FULL_STUDIO_KEY);
  } catch { /* Storage blocked: the choice lasts for this visit only. */ }
}

/**
 * The phone route a device opens for an address without a route, or null for
 * the desktop. Leaving a sub-app that was opened at start uses it too.
 */
export function mobileHomeRoute(hash = ''): string | null {
  return mobileEntryRoute({
    hash,
    coarsePointer: matches(COARSE_POINTER_QUERY),
    narrow: matches(NARROW_QUERY),
    fullStudioChosen: readFullStudioChoice(),
  });
}

function sameRoute(a: MobileRoute | null, b: MobileRoute | null): boolean {
  if (a === null || b === null) return a === b;
  return mobileRoutePath(a) === mobileRoutePath(b);
}

/**
 * Whether the phone view is active, and which page and sub-path it shows,
 * read from the hash (`#/m/<page>/<sub-path>`). The app root injects this
 * service first, so the entry rule runs before the desktop reads the address.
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

  constructor() {
    this.applyEntryRule();
    this.sync();
    this.outside.set(true);
    const follow = () => {
      // A sheet that closes goes back in history and keeps the address.
      if (!sameRoute(parseMobileRoute(window.location.hash), this.state())) this.outside.set(true);
      this.sync();
    };
    window.addEventListener('popstate', follow);
    window.addEventListener('hashchange', follow);
    inject(DestroyRef).onDestroy(() => {
      window.removeEventListener('popstate', follow);
      window.removeEventListener('hashchange', follow);
    });
  }

  /** Show a page, or a sub-path of it, as a new history entry. */
  open(page: MobilePageId, subPath: readonly string[] = []): void {
    const route: MobileRoute = { page, subPath };
    if (sameRoute(route, this.state())) return;
    const from = this.state();
    const state: MobileHistoryState = from ? { mobileFrom: mobileRoutePath(from) } : {};
    this.write(mobileRoutePath(route), 'pushState', state);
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
    if (from === parent) window.history.back();
    else this.write(parent, 'replaceState', {});
  }

  /** Open the phone view from the desktop; an explicit choice clears the full-Studio preference. */
  enter(): void {
    writeFullStudioChoice(false);
    if (this.state()) return;
    this.write(mobileRoutePath({ page: MOBILE_DEFAULT_PAGE, subPath: [] }), 'pushState', {});
  }

  /**
   * "Open the full Studio": remember the choice on this device and leave the
   * phone route, so the desktop starts as it does for `/`. `replace` replaces
   * the current entry instead of adding one, for an entry a sheet pushed.
   */
  leave(replace = false): void {
    writeFullStudioChoice(true);
    this.write(null, replace ? 'replaceState' : 'pushState', {});
  }

  private applyEntryRule(): void {
    const path = mobileHomeRoute(window.location.hash);
    if (path) this.write(path, 'replaceState', window.history.state);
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
