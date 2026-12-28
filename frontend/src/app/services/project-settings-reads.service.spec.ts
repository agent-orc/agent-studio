import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ProjectSettingsReads, projectSettingsInterceptor } from './project-settings-reads.service';

describe('ProjectSettingsReads', () => {
  const url = '/api/projects/settings?project=Demo';
  let reads: ProjectSettingsReads;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(withInterceptors([projectSettingsInterceptor])), provideHttpClientTesting(),
    ] });
    reads = TestBed.inject(ProjectSettingsReads);
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => { http.verify(); vi.useRealTimers(); });

  it('answers all cards of a page with one request, also one that asks after the answer', () => {
    const seen = vi.fn();
    reads.read('Demo').subscribe(seen);
    reads.read('Demo').subscribe(seen);
    http.expectOne(url).flush({ demo: { pickupMode: 'auto' } });
    reads.read('Demo').subscribe(seen);
    expect(seen.mock.calls).toEqual([[{ pickupMode: 'auto' }], [{ pickupMode: 'auto' }], [{ pickupMode: 'auto' }]]);
    reads.read('Other').subscribe(seen);
    http.expectOne('/api/projects/settings?project=Other').flush({});
    expect(seen).toHaveBeenLastCalledWith(undefined);
  });

  it('reads again after a save, before the save is reported to its caller', () => {
    const seen = vi.fn();
    reads.read('Demo').subscribe();
    http.expectOne(url).flush({ Demo: { pickupMode: 'auto' } });
    TestBed.inject(HttpClient).put('/api/projects/Demo/execution-runner', {}).subscribe(() => reads.read('Demo').subscribe(seen));
    // Read while the save runs: it may hold the old value, so it is not shared later.
    reads.read('Demo').subscribe();
    http.expectOne(url).flush({ Demo: { pickupMode: 'auto' } });
    http.expectOne('/api/projects/Demo/execution-runner').flush({});
    http.expectOne(url).flush({ Demo: { pickupMode: 'paused' } });
    expect(seen).toHaveBeenCalledExactlyOnceWith({ pickupMode: 'paused' });
  });

  it('drops the answer after a failed save, a failed read, and ten seconds', () => {
    vi.useFakeTimers();
    const failed = vi.fn();
    reads.read('Demo').subscribe({ error: failed });
    http.expectOne(url).flush({}, { status: 503, statusText: 'Unavailable' });
    expect(failed).toHaveBeenCalledOnce();
    reads.read('Demo').subscribe();
    http.expectOne(url).flush({});
    TestBed.inject(HttpClient).post('/api/v1/projects/PROJ-1/name', {}).subscribe({ error: failed });
    http.expectOne('/api/v1/projects/PROJ-1/name').flush({}, { status: 409, statusText: 'Conflict' });
    reads.read('Demo').subscribe();
    http.expectOne(url).flush({});
    vi.advanceTimersByTime(10_001);
    reads.read('Demo').subscribe();
    http.expectOne(url).flush({});
  });

  it('keeps the answer through reads and writes elsewhere', () => {
    reads.read('Demo').subscribe();
    http.expectOne(url).flush({});
    TestBed.inject(HttpClient).get('/api/projects/Demo/testing').subscribe();
    http.expectOne('/api/projects/Demo/testing').flush({});
    TestBed.inject(HttpClient).post('/api/tasks/reorder', {}).subscribe();
    http.expectOne('/api/tasks/reorder').flush({});
    reads.read('Demo').subscribe();
  });
});
