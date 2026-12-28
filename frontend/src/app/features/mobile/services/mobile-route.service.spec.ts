import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { MOBILE_FULL_STUDIO_KEY, MobileRouteService } from './mobile-route.service';

function setHash(hash: string): void {
  window.history.replaceState(null, '', window.location.pathname + window.location.search + hash);
}

function stubMedia(matches: (query: string) => boolean): void {
  vi.stubGlobal('matchMedia', (query: string) => ({
    matches: matches(query), media: query, onchange: null,
    addListener: () => undefined, removeListener: () => undefined,
    addEventListener: () => undefined, removeEventListener: () => undefined, dispatchEvent: () => false,
  }) as MediaQueryList);
}

function create(): MobileRouteService {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
  return TestBed.inject(MobileRouteService);
}

describe('MobileRouteService', () => {
  const originalHash = window.location.hash;
  let storedChoice: string | null;

  beforeEach(() => {
    storedChoice = localStorage.getItem(MOBILE_FULL_STUDIO_KEY);
    localStorage.removeItem(MOBILE_FULL_STUDIO_KEY);
    stubMedia(() => false);
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    if (storedChoice === null) localStorage.removeItem(MOBILE_FULL_STUDIO_KEY);
    else localStorage.setItem(MOBILE_FULL_STUDIO_KEY, storedChoice);
    setHash(originalHash);
  });

  it('is active for #/m and rewrites it to #/m/decide', () => {
    setHash('#/m');
    const route = create();
    expect(route.active()).toBe(true);
    expect(route.page()).toBe('decide');
    expect(window.location.hash).toBe('#/m/decide');
  });

  it('stays inactive for a desktop route', () => {
    setHash('#/board');
    const route = create();
    expect(route.active()).toBe(false);
    expect(window.location.hash).toBe('#/board');
  });

  it('opens pages and sub-paths as history entries and follows the browser', () => {
    setHash('#/m/decide');
    const route = create();
    route.open('read', ['Agent Studio', 'doc-1']);
    expect(window.location.hash).toBe('#/m/read/Agent%20Studio/doc-1');
    expect(route.page()).toBe('read');
    expect(route.subPath()).toEqual(['Agent Studio', 'doc-1']);

    setHash('#/m/team');
    window.dispatchEvent(new PopStateEvent('popstate'));
    expect(route.page()).toBe('team');
    expect(route.subPath()).toEqual([]);

    setHash('#/board');
    window.dispatchEvent(new HashChangeEvent('hashchange'));
    expect(route.active()).toBe(false);
  });

  it('returns a deep link to its parent page in place', () => {
    setHash('#/m/read/project/doc-1');
    const route = create();
    route.up();
    expect(window.location.hash).toBe('#/m/read/project');
    route.up();
    expect(window.location.hash).toBe('#/m/read');
  });

  it('returns from a document straight to the list', () => {
    setHash('#/m/read');
    const route = create();
    route.open('read', ['project', 'doc-1']);
    const back = vi.spyOn(window.history, 'back').mockImplementation(() => undefined);
    route.up([]);
    expect(back).toHaveBeenCalledOnce();

    setHash('#/m/read/project/doc-1');
    window.dispatchEvent(new HashChangeEvent('hashchange'));
    route.up([]);
    expect(window.location.hash).toBe('#/m/read');
  });

  it('returns to a named parent above a path of several segments', () => {
    setHash('#/m/team/goal/project/key');
    const route = create();
    route.up([]);
    expect(window.location.hash).toBe('#/m/team');
  });

  it('goes back in history when the parent is the entry it came from', () => {
    setHash('#/m/read');
    const route = create();
    route.open('read', ['doc-1']);
    const back = vi.spyOn(window.history, 'back').mockImplementation(() => undefined);
    route.up();
    expect(back).toHaveBeenCalledOnce();
  });

  it('remembers "Open the full Studio" and keeps independent hash segments', () => {
    setHash('#/m/decide&filters=abc');
    const route = create();
    route.leave();
    expect(route.active()).toBe(false);
    expect(window.location.hash).toBe('#filters=abc');
    expect(localStorage.getItem(MOBILE_FULL_STUDIO_KEY)).toBe('1');

    route.enter();
    expect(route.page()).toBe('decide');
    expect(localStorage.getItem(MOBILE_FULL_STUDIO_KEY)).toBeNull();
  });

  it('replaces a sub-path without a new entry, so the in-app back still returns to the list', () => {
    setHash('#/m/decide');
    const route = create();
    route.open('decide', ['one']);
    const entries = window.history.length;
    route.replace('decide', ['card|two']);
    expect(route.subPath()).toEqual(['card|two']);
    expect(window.history.length).toBe(entries);
    const back = vi.spyOn(window.history, 'back').mockImplementation(() => undefined);
    route.up();
    expect(back).toHaveBeenCalledOnce();
  });

  it('knows an address the browser opened, such as the one of a push message, from one the app opened', () => {
    setHash('#/m/decide');
    const service = create();
    expect(service.openedOutside()).toBe(true);
    service.open('decide', ['q1']);
    expect(service.openedOutside()).toBe(false);
    // A sheet that closes keeps the address.
    window.dispatchEvent(new PopStateEvent('popstate'));
    expect(service.openedOutside()).toBe(false);
    setHash('#/m/decide/q2');
    window.dispatchEvent(new PopStateEvent('popstate'));
    expect(service.openedOutside()).toBe(true);
    expect(service.subPath()).toEqual(['q2']);
  });

  describe('entry rule', () => {
    const phoneMedia = (query: string) => query.includes('pointer: coarse') || query.includes('max-width');

    it('sends a phone without a hash route to #/m/decide', () => {
      stubMedia(phoneMedia);
      setHash('');
      const route = create();
      expect(route.page()).toBe('decide');
      expect(window.location.hash).toBe('#/m/decide');
    });

    it('keeps the desktop after "Open the full Studio" on this device', () => {
      stubMedia(phoneMedia);
      localStorage.setItem(MOBILE_FULL_STUDIO_KEY, '1');
      setHash('');
      const route = create();
      expect(route.active()).toBe(false);
      expect(window.location.hash).toBe('');
    });

    it('keeps the desktop for a mouse or a wide window', () => {
      stubMedia(query => query.includes('max-width'));
      setHash('');
      expect(create().active()).toBe(false);
      TestBed.resetTestingModule();
      stubMedia(query => query.includes('pointer: coarse'));
      expect(create().active()).toBe(false);
    });
  });
});
