import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import type { Observable } from 'rxjs';
import { RunGitCacheService } from './run-git-cache.service';
import type { RunDiffResponse, RunFilesResponse } from '../../run-timeline';

/**
 * Covers the per-run files/diff cache that closes the performance gap
 * the operator flagged ("switching between runs and diffs is slow").
 *
 *   1. A repeated `getFiles` for the same (jobId, runIndex, watchPath)
 *      hits the cache and fires zero additional HTTP calls.
 *   2. `getDiff` keys on the path; sibling paths still fan out.
 *   3. `invalidate(jobId, watchPath)` drops every entry for one job
 *      without touching siblings.
 */
describe('RunGitCacheService', () => {
  let service: RunGitCacheService;
  let http: HttpTestingController;

  const filesFixture: RunFilesResponse = {
    runIndex: 1,
    headShaBefore: 'aaa',
    headShaAfter: 'bbb',
    files: [{ status: 'M', path: 'src/x.ts', added: 3, removed: 1 }],
  } as unknown as RunFilesResponse;

  const diffFixture: RunDiffResponse = { diff: '--- a\n+++ b\n' } as RunDiffResponse;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    service = TestBed.inject(RunGitCacheService);
    http = TestBed.inject(HttpTestingController);
    service.clear();
  });

  afterEach(() => {
    try {
      http.verify();
    } finally {
      TestBed.resetTestingModule();
    }
  });

  it('serves a second getFiles from the cache (zero extra requests)', () => {
    service.getFiles('job-a', 1, '/wp').subscribe();
    const req = http.expectOne(r => r.url.endsWith('/api/tasks/job-a/runs/1/files'));
    req.flush(filesFixture);

    let payload: RunFilesResponse | null = null;
    service.getFiles('job-a', 1, '/wp').subscribe(r => (payload = r));
    http.expectNone(r => r.url.endsWith('/api/tasks/job-a/runs/1/files'));
    expect(payload).not.toBeNull();
    expect(payload!.files[0].path).toBe('src/x.ts');
  });

  it('keys diffs by path so different files still round-trip', () => {
    service.getDiff('job-b', 1, 'src/a.ts', '/wp').subscribe();
    http.expectOne(r => r.url.includes('/api/tasks/job-b/runs/1/diff') && r.params.get('path') === 'src/a.ts')
      .flush(diffFixture);

    service.getDiff('job-b', 1, 'src/b.ts', '/wp').subscribe();
    // Sibling path is uncached and must round-trip.
    http.expectOne(r => r.url.includes('/api/tasks/job-b/runs/1/diff') && r.params.get('path') === 'src/b.ts')
      .flush(diffFixture);

    // Re-asking for the original path is a cache hit.
    service.getDiff('job-b', 1, 'src/a.ts', '/wp').subscribe();
    http.expectNone(r => r.url.includes('/api/tasks/job-b/runs/1/diff') && r.params.get('path') === 'src/a.ts');
  });

  it('invalidate drops every entry for one job, leaves siblings alone', () => {
    service.getFiles('job-c', 1, '/wp').subscribe();
    http.expectOne(r => r.url.endsWith('/api/tasks/job-c/runs/1/files')).flush(filesFixture);
    service.getFiles('job-d', 1, '/wp').subscribe();
    http.expectOne(r => r.url.endsWith('/api/tasks/job-d/runs/1/files')).flush(filesFixture);

    service.invalidate('job-c', '/wp');

    // After invalidate, job-c must re-fetch; job-d still hits the cache.
    service.getFiles('job-c', 1, '/wp').subscribe();
    http.expectOne(r => r.url.endsWith('/api/tasks/job-c/runs/1/files')).flush(filesFixture);
    service.getFiles('job-d', 1, '/wp').subscribe();
    http.expectNone(r => r.url.endsWith('/api/tasks/job-d/runs/1/files'));
  });

  describe.each(['files', 'diff'] as const)('shared %s reads', (resource) => {
    const payload = resource === 'files' ? filesFixture : diffFixture;
    const matches = (r: { url: string }) => r.url.endsWith(`/api/tasks/shared/runs/1/${resource}`);
    const read = (): Observable<RunFilesResponse | RunDiffResponse> => resource === 'files'
      ? service.getFiles('shared', 1, '/wp')
      : service.getDiff('shared', 1, 'src/x.ts', '/wp');

    it('starts on subscription and lets any subscriber leave without stranding the others', () => {
      const firstRead = read();
      http.expectNone(matches);
      const received = vi.fn();
      const second = read().subscribe(received);
      const request = http.expectOne(matches);
      const first = firstRead.subscribe();
      http.expectNone(matches);

      second.unsubscribe();
      expect(request.cancelled).toBe(false);
      const remaining = vi.fn();
      read().subscribe(remaining);
      http.expectNone(matches);
      request.flush(payload);
      expect(received).not.toHaveBeenCalled();
      expect(remaining).toHaveBeenCalledExactlyOnceWith(payload);
      expect(first.closed).toBe(true);
    });

    it('cancels on the last unsubscribe and starts fresh on resubscription', () => {
      const reads = read();
      const first = reads.subscribe();
      const request = http.expectOne(matches);
      const second = read().subscribe();
      first.unsubscribe();
      expect(request.cancelled).toBe(false);
      second.unsubscribe();
      expect(request.cancelled).toBe(true);

      const received = vi.fn();
      reads.subscribe(received);
      const replacement = http.expectOne(matches);
      read().subscribe();
      http.expectNone(matches);
      replacement.flush(payload);
      expect(received).toHaveBeenCalledExactlyOnceWith(payload);
    });

    it('delivers failure to every subscriber and shares a retry started in an error handler', () => {
      const firstError = vi.fn();
      const secondError = vi.fn();
      const received = vi.fn();
      read().subscribe({ error: (error) => { firstError(error); read().subscribe(received); } });
      read().subscribe({ error: secondError });
      http.expectOne(matches).flush({ error: 'Read failed.' }, { status: 404, statusText: 'Not Found' });

      expect(firstError).toHaveBeenCalledWith(expect.objectContaining({ status: 404 }));
      expect(secondError).toHaveBeenCalledWith(expect.objectContaining({ status: 404 }));
      const retry = http.expectOne(matches);
      const sharedRetry = vi.fn();
      read().subscribe(sharedRetry);
      http.expectNone(matches);
      retry.flush(payload);
      expect(received).toHaveBeenCalledExactlyOnceWith(payload);
      expect(sharedRetry).toHaveBeenCalledExactlyOnceWith(payload);
    });

    it.each(['invalidate', 'clear'])('keeps an older completion out of the cache after %s', (reset) => {
      const received = vi.fn();
      read().subscribe(received);
      const old = http.expectOne(matches);

      if (reset === 'invalidate') service.invalidate('shared', '/wp');
      else service.clear();
      read().subscribe();
      const fresh = http.expectOne(matches);
      fresh.flush(payload);
      const stale = { ...payload, runIndex: 99 };
      old.flush(stale);

      const cached = vi.fn();
      read().subscribe(cached);
      http.expectNone(matches);
      expect(received).toHaveBeenCalledExactlyOnceWith(stale);
      expect(cached).toHaveBeenCalledExactlyOnceWith(payload);
    });
  });
});
