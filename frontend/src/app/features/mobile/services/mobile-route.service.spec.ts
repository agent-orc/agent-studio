import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { MOBILE_FULL_STUDIO_KEY, MobileRouteService } from './mobile-route.service';

function setHash(hash: string): void {
  window.history.replaceState(null, '', window.location.pathname + window.location.search + hash);
}

function setAddress(address: string): void {
  window.history.replaceState(null, '', address);
}

const SCREENS = { phone: [390, 844], turned: [844, 390], tablet: [820, 1180], desktop: [1280, 800] } as const;

function device(screen: keyof typeof SCREENS, coarse: boolean): void {
  stubMedia(query => coarse && query.includes('pointer: coarse'));
  const [width, height] = SCREENS[screen];
  vi.stubGlobal('screen', { width, height });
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
  const original = window.location.pathname + window.location.search + window.location.hash;
  beforeEach(() => {
    sessionStorage.removeItem(MOBILE_FULL_STUDIO_KEY);
    stubMedia(() => false);
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    sessionStorage.removeItem(MOBILE_FULL_STUDIO_KEY);
    localStorage.removeItem(MOBILE_FULL_STUDIO_KEY);
    setAddress(original);
  });

  it('is active for #/m and rewrites it to #/m/today', () => {
    setHash('#/m');
    const route = create();
    expect(route.active()).toBe(true);
    expect(route.page()).toBe('today');
    expect(window.location.hash).toBe('#/m/today');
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

  it('goes back to the page of the phone view that opened the sub-page, also another one', () => {
    setHash('#/m/today');
    const route = create();
    const back = vi.spyOn(window.history, 'back').mockImplementation(() => undefined);
    route.open('team', ['goal', 'project', 'key']);
    route.up([]);
    expect(back).toHaveBeenCalledTimes(1);
    route.open('now');
    route.up();
    expect(back).toHaveBeenCalledTimes(2);
  });

  it('leads from Operations to Today when the browser opened it, and nowhere from a tab', () => {
    setHash('#/m/now');
    const route = create();
    route.up();
    expect(window.location.hash).toBe('#/m/today');
    route.up();
    expect(window.location.hash).toBe('#/m/today');
  });

  it('remembers "Open the full Studio" in this tab and keeps independent hash segments', () => {
    setHash('#/m/decide&filters=abc');
    const route = create();
    route.leave();
    expect(route.active()).toBe(false);
    expect(window.location.hash).toBe('#filters=abc');
    expect(sessionStorage.getItem(MOBILE_FULL_STUDIO_KEY)).toBe('1');
    expect(localStorage.getItem(MOBILE_FULL_STUDIO_KEY)).toBeNull();

    route.enter();
    expect(route.page()).toBe('today');
    expect(sessionStorage.getItem(MOBILE_FULL_STUDIO_KEY)).toBeNull();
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

  describe('the way back from a card', () => {
    it('leads to where the card was opened, over any page', () => {
      setHash('#/m/now');
      const route = create();
      const back = vi.spyOn(window.history, 'back').mockImplementation(() => undefined);
      route.open('card', ['AGT-1']);
      route.up();
      expect(back).toHaveBeenCalledTimes(1);
      // A question opened from the card returns to the card, not to the list.
      route.open('decide', ['q1']);
      route.up();
      expect(back).toHaveBeenCalledTimes(2);
      expect(window.location.hash).toBe('#/m/decide/q1');
      back.mockRestore();
    });

    it('leads to the start page when the browser opened the address', () => {
      setHash('#/m/card/AGT-1');
      const route = create();
      route.up();
      expect(route.route()).toEqual({ page: 'today', subPath: [] });
    });

    it('is known for a plain link inside the phone view, and a sheet gives its entry to the card', () => {
      setHash('#/m/now');
      const route = create();
      const link = document.createElement('a');
      link.href = '#/m/card/AGT-1';
      document.body.append(link);
      link.click();
      link.remove();
      expect(route.subPath()).toEqual(['AGT-1']);
      expect(window.history.state).toEqual({ mobileFrom: '/m/now' });
      const entries = window.history.length;
      route.open('card', ['AGT-2'], true);
      expect(window.history.length).toBe(entries);
    });
  });

  describe('entry rule', () => {
    it.each(['phone', 'turned'] as const)('opens the phone view for a %s screen', screen => {
      device(screen, true);
      for (const hash of ['', '#/board', '#filters=abc']) {
        setHash(hash);
        expect(create().page(), hash).toBe('today');
        TestBed.resetTestingModule();
      }
    });

    it('keeps the desktop for a mouse, a tablet or a computer', () => {
      for (const [screen, coarse] of [['phone', false], ['tablet', true], ['desktop', false], ['desktop', true]] as const) {
        device(screen, coarse);
        setHash('#/board');
        expect(create().active(), screen).toBe(false);
        expect(window.location.hash).toBe('#/board');
        TestBed.resetTestingModule();
      }
    });

    it('keeps the desktop in the tab that chose the full Studio', () => {
      device('phone', true);
      sessionStorage.setItem(MOBILE_FULL_STUDIO_KEY, '1');
      setHash('');
      expect(create().active()).toBe(false);
      expect(window.location.hash).toBe('');
    });

    it('ignores and removes the old choice of this device', () => {
      device('phone', true);
      localStorage.setItem(MOBILE_FULL_STUDIO_KEY, '1');
      setHash('');
      expect(create().page()).toBe('today');
      expect(localStorage.getItem(MOBILE_FULL_STUDIO_KEY)).toBeNull();
    });

    it('applies to a saved address that is opened over the phone view', () => {
      device('phone', true);
      setHash('#/m/read');
      const route = create();
      setHash('#/board');
      window.dispatchEvent(new PopStateEvent('popstate'));
      expect(route.page()).toBe('today');
      setHash('#/tasks/AGT-1');
      window.dispatchEvent(new PopStateEvent('popstate'));
      expect(route.route()).toEqual({ page: 'card', subPath: ['AGT-1'] });
      setHash('#/decisions/DEC-AGT-1');
      window.dispatchEvent(new PopStateEvent('popstate'));
      expect(route.active()).toBe(false);
      // The full Studio is open now; Back from the phone view returns to its pages.
      route.enter();
      setHash('#/board');
      window.dispatchEvent(new PopStateEvent('popstate'));
      expect(route.active()).toBe(false);
    });

    it('lets a link of the phone view open a page of the full Studio, also after a reload', () => {
      device('phone', true);
      setAddress('/?lang=en#/m/now');
      const route = create();
      const link = document.createElement('a');
      link.href = '/#/workspace/settings/operations';
      document.body.append(link);
      const stay = (event: Event) => event.preventDefault();
      window.addEventListener('click', stay);
      link.click();
      window.removeEventListener('click', stay);
      link.remove();
      setHash('#/workspace/settings/operations');
      window.dispatchEvent(new PopStateEvent('popstate'));
      expect(route.active()).toBe(false);
      TestBed.resetTestingModule();
      expect(create().active()).toBe(false);
      expect(window.location.hash).toBe('#/workspace/settings/operations');
    });
  });

  describe('short address', () => {
    // index.html names the base; without it the base would follow the address.
    const base = document.createElement('base');
    base.href = '/';
    beforeEach(() => document.head.prepend(base));
    afterEach(() => base.remove());

    it.each([
      ['/m', '/#/m/today'], ['/m/', '/#/m/today'], ['/m/read', '/#/m/read'], ['/m/unknown', '/#/m/today'],
      ['/m?lang=en', '/?lang=en#/m/today'], ['/m/team/goal/PROJ-1/G1', '/#/m/team/goal/PROJ-1/G1'], ['/m#/m/now', '/#/m/now'],
    ])('%s becomes %s on a computer without a history entry', (address, expected) => {
      device('desktop', false);
      setAddress(address);
      const entries = window.history.length;
      expect(create().active()).toBe(true);
      expect(window.location.pathname + window.location.search + window.location.hash).toBe(expected);
      expect(window.history.length).toBe(entries);
    });

    it('leaves other paths alone', () => {
      device('desktop', false);
      setAddress('/magazine');
      expect(create().active()).toBe(false);
      expect(window.location.pathname).toBe('/magazine');
    });
  });
});
