import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { SubAppLeaveGuard } from './sub-app-leave-guard';
import { SubAppRouteService } from './sub-app-route.service';

const APP = '#/apps/morning-round/alpha/all';
const LOSS = { title: 'Leave?', message: 'An answer is not sent.' };

describe('SubAppLeaveGuard', () => {
  const original = window.location.hash;
  const confirm = vi.fn<(options: object) => Promise<boolean>>();
  let guard: SubAppLeaveGuard;
  let route: SubAppRouteService;
  const setHash = (hash: string) => window.history.replaceState(null, '', window.location.pathname + window.location.search + hash);
  const turn = () => new Promise(resolve => setTimeout(resolve));

  beforeEach(() => {
    setHash(APP);
    confirm.mockReset().mockResolvedValue(false);
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), SubAppLeaveGuard, { provide: ConfirmDialogService, useValue: { confirm } }] });
    route = TestBed.inject(SubAppRouteService);
    guard = TestBed.inject(SubAppLeaveGuard);
  });
  afterEach(() => {
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    setHash(original);
  });

  it('leaves at once while nothing is lost, else only after the person agreed', async () => {
    const leave = vi.fn();
    guard.run(leave);
    expect(leave).toHaveBeenCalledTimes(1);
    expect(confirm).not.toHaveBeenCalled();
    guard.loss.set(LOSS);
    guard.run(leave);
    await turn();
    expect(confirm).toHaveBeenCalledWith(expect.objectContaining(LOSS));
    expect(leave).toHaveBeenCalledTimes(1);
    confirm.mockResolvedValue(true);
    guard.run(leave);
    await turn();
    expect(leave).toHaveBeenCalledTimes(2);
  });

  it('keeps the page open when the address changed, and tells the other surfaces', async () => {
    const seen = vi.fn(() => window.location.hash);
    window.addEventListener('popstate', seen);
    guard.loss.set(LOSS);
    setHash('#/board');
    window.dispatchEvent(new PopStateEvent('popstate'));
    await turn();
    expect(confirm).toHaveBeenCalledTimes(1);
    expect(seen.mock.results.map(call => call.value), 'they end at the page that stays').toEqual([APP, APP]);
    expect(window.location.hash).toBe(APP);
    expect(route.route()?.subPath).toEqual(['alpha', 'all']);

    const back = vi.spyOn(window.history, 'back').mockImplementation(() => undefined);
    confirm.mockResolvedValue(true);
    setHash('#/board');
    window.dispatchEvent(new PopStateEvent('popstate'));
    await turn();
    expect(back).toHaveBeenCalledTimes(1);
    seen.mockClear();
    setHash('#/board');
    window.dispatchEvent(new PopStateEvent('popstate'));
    window.removeEventListener('popstate', seen);
    expect(seen, 'the way out is free after the person agreed').toHaveBeenCalledTimes(1);
    expect(route.active()).toBe(false);
  });

  it('does not ask for a page of the same sub-app', () => {
    guard.loss.set(LOSS);
    setHash('#/apps/morning-round/alpha/minutes');
    window.dispatchEvent(new PopStateEvent('popstate'));
    expect(confirm).not.toHaveBeenCalled();
    expect(route.route()?.subPath).toEqual(['alpha', 'minutes']);
  });

  it('asks at a link to another page, not at one inside the sub-app or in a new tab', () => {
    guard.loss.set(LOSS);
    const click = (href: string, target = '') => {
      const link = Object.assign(document.createElement('a'), { href, target });
      document.body.append(link);
      const event = new MouseEvent('click', { bubbles: true, cancelable: true });
      // jsdom follows links to a hash; the last listener stops it.
      const held = { value: false };
      window.addEventListener('click', last => { held.value = last.defaultPrevented; last.preventDefault(); }, { once: true });
      link.dispatchEvent(event);
      link.remove();
      return held.value;
    };
    expect(click('#/apps/morning-round/alpha/minutes')).toBe(false);
    expect(click('#/tasks/A-1', '_blank')).toBe(false);
    expect(confirm).not.toHaveBeenCalled();
    expect(click('#/tasks/A-1')).toBe(true);
    expect(confirm).toHaveBeenCalledTimes(1);
  });

  it('holds a closing tab only while something is lost', () => {
    const close = () => {
      const event = new Event('beforeunload', { cancelable: true });
      window.dispatchEvent(event);
      return event.defaultPrevented;
    };
    expect(close()).toBe(false);
    guard.loss.set(LOSS);
    expect(close()).toBe(true);
  });
});
