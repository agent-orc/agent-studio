import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { serverConnectionInterceptor } from '../../../services/server-connection.service';
import { MobileConnectionService } from './mobile-connection.service';

const STATUS = '/api/auth/status';

describe('MobileConnectionService', () => {
  let http: HttpTestingController;
  let connection: MobileConnectionService;

  beforeEach(() => {
    vi.useFakeTimers();
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), provideHttpClient(withInterceptors([serverConnectionInterceptor])), provideHttpClientTesting(),
    ] });
    http = TestBed.inject(HttpTestingController);
    connection = TestBed.inject(MobileConnectionService);
  });
  afterEach(() => { TestBed.resetTestingModule(); vi.useRealTimers(); });

  function fail(status: number): void {
    TestBed.inject(HttpClient).get('/api/x').subscribe({ error: () => undefined });
    const request = http.expectOne('/api/x');
    if (status === 0) request.error(new ProgressEvent('error'));
    else request.flush(null, { status, statusText: 'Error' });
    TestBed.tick();
  }

  it('counts a lost connection and the service worker\'s 504 as offline, not an error of the server', () => {
    fail(500);
    expect(connection.offline()).toBe(false);
    fail(504);
    expect(connection.offline()).toBe(true);
  });

  it('asks less and less often until the server answers, and then lets the pages read again', () => {
    const read = vi.fn();
    TestBed.runInInjectionContext(() => connection.onReturn(read));
    TestBed.tick();
    fail(0);
    for (const wait of [1000, 2000, 4000]) {
      vi.advanceTimersByTime(wait - 1);
      http.expectNone(STATUS);
      vi.advanceTimersByTime(1);
      http.expectOne(STATUS).error(new ProgressEvent('error'));
    }
    vi.advanceTimersByTime(8000);
    expect(read).not.toHaveBeenCalled();
    http.expectOne(STATUS).flush({ profile: 'local', bootstrapRequired: false, authenticated: false });
    TestBed.tick();
    expect(connection.offline()).toBe(false);
    expect(read).toHaveBeenCalledOnce();
    // One route that always fails must not make the pages read again without a pause.
    fail(0);
    vi.advanceTimersByTime(8000);
    http.expectNone(STATUS);
    vi.advanceTimersByTime(8000);
    http.expectOne(STATUS);
  });

  it('asks at once when the browser reports the connection back', () => {
    window.dispatchEvent(new Event('offline'));
    TestBed.tick();
    expect(connection.line()).toBe('Offline.');
    window.dispatchEvent(new Event('online'));
    http.expectOne(STATUS).flush({ profile: 'local', bootstrapRequired: false, authenticated: false });
    expect(connection.line()).toBeNull();
  });
});
