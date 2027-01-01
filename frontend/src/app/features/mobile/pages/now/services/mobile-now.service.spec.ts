import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import type { NowResponse } from '../models/now.model';
import { LIVE_REFRESH_MS } from '../../../services/live-answer';
import { MobileNowService } from './mobile-now.service';

const URL = '/api/operator/now';
const ANSWER = { timeZone: 'UTC', unavailable: [] } as unknown as NowResponse;

describe('MobileNowService', () => {
  let visibility: DocumentVisibilityState;
  let service: MobileNowService;
  let http: HttpTestingController;
  let stop: () => void;

  beforeEach(() => {
    vi.useFakeTimers();
    visibility = 'visible';
    vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => visibility);
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    service = TestBed.inject(MobileNowService);
    http = TestBed.inject(HttpTestingController);
    stop = service.watch();
  });

  afterEach(() => {
    stop();
    vi.useRealTimers();
    vi.restoreAllMocks();
    TestBed.resetTestingModule();
  });

  function show(next: DocumentVisibilityState): void {
    visibility = next;
    document.dispatchEvent(new Event('visibilitychange'));
  }

  it('refreshes every 20 seconds while visible, not while hidden, and at once on return', () => {
    http.expectOne(URL).flush(ANSWER);
    vi.advanceTimersByTime(LIVE_REFRESH_MS - 1);
    http.expectNone(URL);
    vi.advanceTimersByTime(1);
    http.expectOne(URL).flush(ANSWER);

    show('hidden');
    vi.advanceTimersByTime(LIVE_REFRESH_MS * 5);
    http.expectNone(URL);
    show('visible');
    http.expectOne(URL).flush(ANSWER);
    vi.advanceTimersByTime(LIVE_REFRESH_MS);
    http.expectOne(URL).flush(ANSWER);

    stop();
    vi.advanceTimersByTime(LIVE_REFRESH_MS * 2);
    show('visible');
    http.expectNone(URL);
  });

  it('keeps the last answer and its age when a refresh fails, and recovers', () => {
    http.expectOne(URL).flush(ANSWER);
    expect(service.ageMs()).toBe(0);
    for (let failure = 0; failure < 9; failure++) {
      vi.advanceTimersByTime(LIVE_REFRESH_MS);
      http.expectOne(URL).flush('down', { status: 503, statusText: 'Unavailable' });
    }
    expect(service.failed()).toBe(true);
    expect(service.response()).toEqual(ANSWER);
    expect(service.ageMs()).toBe(9 * LIVE_REFRESH_MS);
    vi.advanceTimersByTime(LIVE_REFRESH_MS);
    http.expectOne(URL).flush(ANSWER);
    expect(service.failed()).toBe(false);
    expect(service.ageMs()).toBe(0);
  });

  it('counts a request without an answer as failed', async () => {
    const open = http.expectOne(URL);
    vi.advanceTimersByTime(15_000);
    expect(open.cancelled).toBe(true);
    await vi.advanceTimersByTimeAsync(0);
    expect(service.failed()).toBe(true);
  });
});
