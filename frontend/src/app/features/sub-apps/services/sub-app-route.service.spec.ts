import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { STUDIO_HOME_ROUTE, SUB_APP_START_KEY, SubAppRouteService } from './sub-app-route.service';
import { visitHasAddress } from '../models/sub-app-route';

const APP = '#/apps/morning-round';

function setAddress(address: string, state: unknown = null): void {
  window.history.replaceState(state, '', window.location.pathname + address);
}

function create(home: string | null = null): SubAppRouteService {
  TestBed.configureTestingModule({
    providers: [provideZonelessChangeDetection(), { provide: STUDIO_HOME_ROUTE, useValue: () => home }],
  });
  return TestBed.inject(SubAppRouteService);
}

describe('SubAppRouteService', () => {
  const original = window.location.search + window.location.hash;
  let storedChoice: string | null;

  beforeEach(() => {
    storedChoice = localStorage.getItem(SUB_APP_START_KEY);
    localStorage.removeItem(SUB_APP_START_KEY);
    setAddress('');
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    if (storedChoice === null) localStorage.removeItem(SUB_APP_START_KEY);
    else localStorage.setItem(SUB_APP_START_KEY, storedChoice);
    setAddress(original);
  });

  it('reads the sub-app and its decoded sub-path, and writes the canonical address', () => {
    setAddress(`${APP}/Agent%20Studio/&filters=abc`);
    const route = create();
    expect(route.app()?.name).toBe('Morning round');
    expect(route.route()?.subPath).toEqual(['Agent Studio']);
    expect(window.location.hash).toBe(`${APP}/Agent%20Studio&filters=abc`);
  });

  it('opens a page inside the sub-app and keeps the way back', () => {
    setAddress('#/board&filters=abc');
    const route = create();
    route.open(['nowhere']);
    expect(window.location.hash).toBe('#/board&filters=abc');
    route.enter('morning-round');
    expect(route.href(['Agent Studio', 'all'])).toBe(`${APP}/Agent%20Studio/all&filters=abc`);
    const entries = window.history.length;
    route.open(['one', 'all'], true);
    expect(window.history.length).toBe(entries);
    expect(route.route()?.subPath).toEqual(['one', 'all']);
    route.open(['one', 'review-lead']);
    expect(window.location.hash).toBe(`${APP}/one/review-lead&filters=abc`);
    route.leave();
    expect(window.location.hash).toBe('#/board&filters=abc');
  });

  it('stays inactive for the addresses of other surfaces', () => {
    setAddress('#/m/decide');
    expect(create().active()).toBe(false);
    expect(window.location.hash).toBe('#/m/decide');
  });

  it('opens the normal Studio for an unknown id, at start and later', () => {
    setAddress('#/apps/nope&filters=abc');
    const route = create('/m/decide');
    expect(route.active()).toBe(false);
    expect(window.location.hash).toBe('#/m/decide&filters=abc');

    setAddress('#/apps');
    window.dispatchEvent(new HashChangeEvent('hashchange'));
    expect(route.active()).toBe(false);
    expect(window.location.hash).toBe('#/m/decide');
  });

  it('returns to the page it was opened from and tells the other route readers', () => {
    setAddress('#/board&filters=abc');
    const route = create('/m/decide');
    route.enter('morning-round');
    expect(route.active()).toBe(true);
    expect(window.location.hash).toBe(`${APP}&filters=abc`);

    const heard = vi.fn(() => window.location.hash);
    window.addEventListener('popstate', heard, { once: true });
    route.leave();
    expect(route.active()).toBe(false);
    expect(heard).toHaveReturnedWith('#/board&filters=abc');
  });

  it('keeps the way back over a reload', () => {
    setAddress(APP, { subAppFrom: '/m/team' });
    const route = create('/m/decide');
    route.leave();
    expect(window.location.hash).toBe('#/m/team');
  });

  it('returns to the page before a followed link, also from a sub-path', () => {
    setAddress('#/decisions/needs');
    const route = create();
    const base = window.location.href.split('#')[0];
    const follow = (from: string, to: string) => {
      window.history.pushState(null, '', to);
      window.dispatchEvent(new PopStateEvent('popstate'));
      window.dispatchEvent(new HashChangeEvent('hashchange', { oldURL: base + from }));
    };
    follow('#/decisions/needs', APP);
    follow(APP, `${APP}/casey`);
    expect(route.route()?.subPath).toEqual(['casey']);
    expect(window.history.state).toEqual({ subAppFrom: '/decisions/needs' });
    route.leave();
    expect(window.location.hash).toBe('#/decisions/needs');
  });

  it('follows browser Back out of the sub-app', () => {
    const route = create();
    route.enter('morning-round');
    setAddress('#/board');
    window.dispatchEvent(new PopStateEvent('popstate'));
    expect(route.active()).toBe(false);
  });

  describe('open at start on this device', () => {
    it('is stored, survives "Studio" and is cleared by the same setting', () => {
      const route = create();
      route.enter('morning-round');
      expect(route.opensAtStart()).toBe(false);
      route.setOpenAtStart(true);
      expect(route.opensAtStart()).toBe(true);
      route.leave();
      expect(localStorage.getItem(SUB_APP_START_KEY)).toBe('morning-round');
      route.enter('morning-round');
      route.setOpenAtStart(false);
      expect(route.opensAtStart()).toBe(false);
      expect(localStorage.getItem(SUB_APP_START_KEY)).toBeNull();
    });

    it('opens the sub-app for a visit without an address, and "Studio" opens this device\'s Studio', () => {
      localStorage.setItem(SUB_APP_START_KEY, 'morning-round');
      const route = create('/m/decide');
      expect(window.location.hash).toBe(APP);
      expect(route.opensAtStart()).toBe(true);
      route.leave();
      expect(window.location.hash).toBe('#/m/decide');
    });

    for (const address of ['#/board', '#filters=abc', '?task=AGT-1']) {
      it(`gives way to the address ${address}`, () => {
        localStorage.setItem(SUB_APP_START_KEY, 'morning-round');
        setAddress(address);
        expect(create().active()).toBe(false);
        expect(window.location.search + window.location.hash).toBe(address);
      });
    }

    it('gives way to a path of its own, such as the return from GitHub', () => {
      const visit = { pathname: '/', search: '', hash: '', basePath: '/' };
      expect(visitHasAddress(visit)).toBe(false);
      expect(visitHasAddress({ ...visit, pathname: '/github-app/callback' })).toBe(true);
    });

    it('opens the normal Studio for a sub-app that no longer exists', () => {
      localStorage.setItem(SUB_APP_START_KEY, 'removed');
      expect(create().active()).toBe(false);
      expect(window.location.hash).toBe('');
    });
  });
});
