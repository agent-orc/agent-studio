import { DestroyRef, Injectable, InjectionToken, computed, inject, signal } from '@angular/core';
import { routePathOf, routeSegmentOf, withRouteSegment } from '../../../core/navigation/url-hash.util';
import { parseSubAppRoute, subAppRoutePath, visitHasAddress, type SubAppRoute } from '../models/sub-app-route';
import { findSubApp } from '../sub-app.registry';

/** Id of the sub-app this device opens at start. */
export const SUB_APP_START_KEY = 'atp.studio.sub-app.start';

/** The route path the normal Studio opens on this device without an address, or null for the desktop. */
export const STUDIO_HOME_ROUTE = new InjectionToken<() => string | null>('STUDIO_HOME_ROUTE', {
  providedIn: 'root', factory: () => () => null,
});

interface SubAppHistoryState {
  /** Route the sub-app was opened from, '' for a page without a route; absent when no page was open before. */
  readonly subAppFrom?: string;
}

function readStartChoice(): string | null {
  try { return localStorage.getItem(SUB_APP_START_KEY); } catch { return null; }
}

function writeStartChoice(id: string | null): void {
  try {
    if (id) localStorage.setItem(SUB_APP_START_KEY, id);
    else localStorage.removeItem(SUB_APP_START_KEY);
  } catch { /* Storage blocked: the choice lasts for this visit only. */ }
}

function sameRoute(a: SubAppRoute | null, b: SubAppRoute | null): boolean {
  if (a === null || b === null) return a === b;
  return subAppRoutePath(a) === subAppRoutePath(b);
}

/**
 * Whether a sub-app is open, and which one, read from the hash
 * (`#/apps/<id>/<sub-path>`). The app root injects this service before the
 * phone route, so the choice "Open at start on this device" comes after an
 * address in the link and before the phone rule. An unknown id opens the
 * normal Studio.
 */
@Injectable({ providedIn: 'root' })
export class SubAppRouteService {
  private readonly homeRoute = inject(STUDIO_HOME_ROUTE);
  private readonly state = signal<SubAppRoute | null>(null, { equal: sameRoute });
  private readonly startId = signal(readStartChoice());
  /** Where "Studio" returns to, for entries a link inside the sub-app added. */
  private from: string | undefined;
  private corrected = false;
  /** Asked when the address leaves the open sub-app; true keeps its page open. */
  private keepsOpen: (() => boolean) | null = null;

  readonly route = this.state.asReadonly();
  /** True while the address names a sub-app; the Studio shell stays unmounted then. */
  readonly active = computed(() => this.state() !== null);
  /** The open sub-app's manifest. */
  readonly app = computed(() => findSubApp(this.state()?.id));
  readonly opensAtStart = computed(() => this.active() && this.startId() === this.state()?.id);

  constructor() {
    this.applyStartChoice();
    this.sync();
    const onPop = () => {
      if (this.stay()) return;
      this.corrected = false;
      this.sync();
    };
    const onHash = (event: HashChangeEvent) => {
      if (this.stay()) return;
      this.corrected = false;
      this.sync();
      this.rememberPageBefore(event.oldURL);
    };
    window.addEventListener('popstate', onPop);
    window.addEventListener('hashchange', onHash);
    inject(DestroyRef).onDestroy(() => {
      window.removeEventListener('popstate', onPop);
      window.removeEventListener('hashchange', onHash);
    });
  }

  /**
   * Open a sub-app from a Studio menu. `replace` replaces the current entry
   * instead of adding one, for an entry a sheet pushed.
   */
  enter(id: string, replace = false): void {
    if (!findSubApp(id)) return;
    const from = routeSegmentOf(window.location.hash) ?? '';
    const state: SubAppHistoryState = { subAppFrom: from };
    window.history[replace ? 'replaceState' : 'pushState'](state, '', this.url(subAppRoutePath({ id, subPath: [] })));
    this.sync();
  }

  /** Address of a page inside the open sub-app, for its links; the filters of other surfaces stay in it. */
  href(subPath: readonly string[]): string {
    const route = this.state();
    return withRouteSegment(window.location.hash, route && subAppRoutePath({ id: route.id, subPath }));
  }

  /** Open a page inside the open sub-app; `replace` corrects the address without a new history entry. */
  open(subPath: readonly string[], replace = false): void {
    if (!this.active()) return;
    this.corrected = replace;
    const state: SubAppHistoryState = this.from === undefined ? {} : { subAppFrom: this.from };
    window.history[replace ? 'replaceState' : 'pushState'](state, '',
      window.location.pathname + window.location.search + this.href(subPath));
    this.sync();
  }

  /**
   * Ask `keepsOpen` whenever Back or a typed address leaves the sub-app. Its
   * page never closes meanwhile, so what it holds is not lost. Returns the way
   * to stop asking.
   */
  askBeforeLeaving(keepsOpen: () => boolean): () => void {
    this.keepsOpen = keepsOpen;
    return () => { if (this.keepsOpen === keepsOpen) this.keepsOpen = null; };
  }

  /** Whether the sub-app itself completed the current address, so the person took no step. */
  addressCorrected(): boolean {
    return this.corrected;
  }

  /**
   * "Studio": return to the page the sub-app was opened from. Without one, as
   * after the start choice or a link, the normal Studio opens as it does on
   * this device without an address. The start choice stays.
   */
  leave(): void {
    const from = this.from;
    window.history.pushState({}, '', this.url(from === undefined ? this.homeRoute() : from || null));
    this.sync();
    this.announce();
  }

  /** Set or clear "Open at start on this device" for the open sub-app. */
  setOpenAtStart(open: boolean): void {
    const id = open ? this.state()?.id ?? null : null;
    this.startId.set(id);
    writeStartChoice(id);
  }

  /** The address already changed: when the sub-app keeps its page, that page goes back on top of it. */
  private stay(): boolean {
    const open = this.state();
    if (!open) return false;
    const next = parseSubAppRoute(window.location.hash);
    if (next !== null && next !== 'unknown' && next.id === open.id) return false;
    if (!this.keepsOpen?.()) return false;
    this.open(open.subPath);
    this.announce();
    return true;
  }

  /** pushState is silent; the phone view and the task selection follow the address as for browser Back. */
  private announce(): void {
    window.dispatchEvent(new PopStateEvent('popstate', { state: window.history.state }));
  }

  private applyStartChoice(): void {
    const app = findSubApp(this.startId());
    const { pathname, search, hash } = window.location;
    if (!app || visitHasAddress({ pathname, search, hash, basePath: new URL(document.baseURI).pathname })) return;
    window.history.replaceState(window.history.state, '', this.url(subAppRoutePath({ id: app.id, subPath: [] })));
  }

  private sync(): void {
    const parsed = parseSubAppRoute(window.location.hash);
    if (parsed === 'unknown') {
      window.history.replaceState(window.history.state, '', this.url(this.homeRoute()));
    } else if (parsed && routePathOf(window.location.hash) !== subAppRoutePath(parsed)) {
      window.history.replaceState(window.history.state, '', this.url(subAppRoutePath(parsed)));
    }
    const route = parsed === 'unknown' ? null : parsed;
    this.from = route ? this.entryFrom() ?? this.from : undefined;
    this.state.set(route);
  }

  /** A followed link adds an entry without state: note the page before it, so a reload keeps the way back. */
  private rememberPageBefore(oldUrl: string): void {
    if (!this.active() || this.entryFrom() !== undefined) return;
    const before = oldUrl ? new URL(oldUrl).hash : null;
    if (before !== null && parseSubAppRoute(before) === null) this.from = routeSegmentOf(before) ?? '';
    if (this.from === undefined) return;
    window.history.replaceState({ ...(window.history.state ?? {}), subAppFrom: this.from }, '', window.location.href);
  }

  private entryFrom(): string | undefined {
    return (window.history.state as SubAppHistoryState | null)?.subAppFrom;
  }

  private url(path: string | null): string {
    return window.location.pathname + window.location.search + withRouteSegment(window.location.hash, path);
  }
}
