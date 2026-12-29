import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ServerRestartService } from './server-restart.service';

describe('ServerRestartService', () => {
  const url = '/api/system/restart';
  let http: HttpTestingController;

  beforeEach(() => {
    vi.useFakeTimers();
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    http.verify();
    vi.useRealTimers();
  });

  it('lets banners read the notice without starting a poll', () => {
    const restart = TestBed.inject(ServerRestartService);
    expect(restart.visible()).toBe(false);
    vi.advanceTimersByTime(5000);
    http.expectNone(url);
  });

  it('keeps the warning through an outage and clears it on a healthy reply', () => {
    const restart = TestBed.inject(ServerRestartService);
    restart.start();
    expect(restart.visible()).toBe(false);
    vi.advanceTimersByTime(0);
    http.expectOne(url).flush({ restarting: true });
    expect(restart.visible()).toBe(true);
    vi.advanceTimersByTime(5000);
    http.expectOne(url).error(new ProgressEvent('offline'));
    expect(restart.visible()).toBe(true);
    vi.advanceTimersByTime(5000);
    const stalled = http.expectOne(url);
    vi.advanceTimersByTime(4000);
    expect(stalled.cancelled).toBe(true);
    expect(restart.visible()).toBe(true);
    vi.advanceTimersByTime(1000);
    http.expectOne(url).flush({ restarting: false });
    expect(restart.visible()).toBe(false);
  });
});
