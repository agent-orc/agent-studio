import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { DestroyRef, provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { expect, it, vi } from 'vitest';
import { USAGE_COCKPIT_REFRESH_MS, UsageCockpitService } from './usage-cockpit.service';

it('usage snapshot: not loaded, failed, loaded, and not loaded again for another workspace (AGT-5403)', () => {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
  const http = TestBed.inject(HttpTestingController);
  const usage = TestBed.inject(UsageCockpitService);
  expect([usage.read.state(), usage.readFailed()]).toEqual(['not-loaded', false]);
  usage.refresh();
  http.expectOne('/api/usage/cockpit').flush({}, { status: 500, statusText: 'Server Error' });
  expect([usage.read.state(), usage.read.loadedAt(), usage.readFailed()]).toEqual(['failed', null, true]);
  usage.read.retry();
  http.expectOne('/api/usage/cockpit').flush({ clis: [], runs: [], slots: [] });
  expect([usage.read.state(), usage.readFailed()]).toEqual(['loaded', false]);
  usage.setWorkspace('ws-other');
  expect([usage.read.state(), usage.snapshot()]).toEqual(['not-loaded', null]);
});

it('lets a slow quota read finish across polling ticks and still replaces it on a workspace switch', () => {
  vi.useFakeTimers();
  try {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const http = TestBed.inject(HttpTestingController);
    const usage = TestBed.inject(UsageCockpitService);
    usage.connect(TestBed.inject(DestroyRef));
    const first = http.expectOne('/api/usage/cockpit');
    vi.advanceTimersByTime(2 * USAGE_COCKPIT_REFRESH_MS);
    expect(first.cancelled).toBe(false);
    first.flush({ workspaceId: 'original' });
    expect(usage.snapshot()?.workspaceId).toBe('original');

    vi.advanceTimersByTime(USAGE_COCKPIT_REFRESH_MS);
    const pending = http.expectOne('/api/usage/cockpit');
    usage.setWorkspace('next');
    expect(pending.cancelled).toBe(true);
    http.expectOne('/api/usage/cockpit?workspaceId=next').flush({ workspaceId: 'next' });
    expect(usage.snapshot()?.workspaceId).toBe('next');

    vi.advanceTimersByTime(USAGE_COCKPIT_REFRESH_MS);
    const stalled = http.expectOne('/api/usage/cockpit?workspaceId=next');
    expect(stalled.request.timeout).toBeGreaterThan(2 * USAGE_COCKPIT_REFRESH_MS);
    stalled.error(new ProgressEvent('timeout'));
    expect(usage.readFailed()).toBe(true);
    expect(usage.snapshot()?.workspaceId).toBe('next');
    vi.advanceTimersByTime(USAGE_COCKPIT_REFRESH_MS);
    http.expectOne('/api/usage/cockpit?workspaceId=next').flush({ workspaceId: 'next' });
    expect(usage.readFailed()).toBe(false);
    http.verify();
  } finally {
    TestBed.resetTestingModule();
    vi.useRealTimers();
  }
});
