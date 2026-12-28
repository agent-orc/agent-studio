import { afterEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { MobileBadgesService } from './mobile-badges.service';

describe('MobileBadgesService', () => {
  const app = navigator as unknown as Record<string, unknown>;
  afterEach(() => {
    TestBed.resetTestingModule();
    delete app['setAppBadge'];
    delete app['clearAppBadge'];
  });

  it('shows the count of Decide on the app icon, and nothing at zero or after the phone view closed', () => {
    const set = vi.fn(() => Promise.resolve());
    const clear = vi.fn(() => Promise.reject(new Error('not allowed')));
    Object.assign(app, { setAppBadge: set, clearAppBadge: clear });
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const badges = TestBed.inject(MobileBadgesService);
    badges.set('decide', 3);
    badges.set('read', 9);
    TestBed.tick();
    expect(set.mock.calls).toEqual([[3]]);
    clear.mockClear();
    badges.set('decide', 0);
    TestBed.tick();
    expect(clear).toHaveBeenCalledOnce();
    TestBed.resetTestingModule();
    expect(clear).toHaveBeenCalledTimes(2);
  });
});
