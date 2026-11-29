import { Injectable, inject } from '@angular/core';
import { defer, Observable, of, shareReplay, tap } from 'rxjs';
import { TaskService } from '../../../services/task.service';
import type { RunFilesResponse, RunDiffResponse } from '../../run-timeline';

interface ReadCache<T> {
  values: Map<string, { value: T; at: number }>;
  inFlight: Map<string, Observable<T>>;
}

/**
 * In-memory cache for the SHA-range answers behind the run git viewer:
 * `GET /api/tasks/{id}/runs/{i}/files` and
 * `GET /api/tasks/{id}/runs/{i}/diff?path=...`.
 *
 * Why this exists: clicking back into a previously-visible run used to
 * re-spawn the backend `git diff`. The backend now memoises the SHA
 * range too (`GitService` LRU), but the frontend round-trip still costs
 * an HTTP queue slot + JSON parse. Caching the response on the browser
 * side makes a re-open of the same run a single map lookup (target:
 * sub-30ms on a warm cache, same as the TaskDetail prefetch path).
 *
 * Invalidation:
 *   - `invalidate(jobId, watchPath)` drops every entry for a job after
 *     a mutation that may have advanced the run set (start / continue /
 *     stop, lane move, manual summary regen).
 *   - `clear()` wipes everything on lane / project change.
 *
 * SHA ranges themselves are content-addressed, so for a finished run the
 * answer truly never changes — we could keep entries forever — but a
 * small bounded LRU is friendlier to long sessions, and matches the
 * shape of the existing `TaskDetailPrefetchService`.
 */
@Injectable({ providedIn: 'root' })
export class RunGitCacheService {
  private readonly jobService = inject(TaskService);

  private static readonly TTL_MS = 60_000;
  private static readonly LIMIT = 128;

  private readonly files: ReadCache<RunFilesResponse> = { values: new Map(), inFlight: new Map() };
  private readonly diffs: ReadCache<RunDiffResponse> = { values: new Map(), inFlight: new Map() };

  getFiles(jobId: string, runIndex: number, watchPath: string): Observable<RunFilesResponse> {
    const key = this.taskPrefix(jobId, watchPath) + runIndex;
    return this.read(this.files, key, () => this.jobService.getRunFiles(jobId, runIndex, watchPath));
  }

  getDiff(
    jobId: string,
    runIndex: number,
    path: string,
    watchPath: string,
  ): Observable<RunDiffResponse> {
    const key = `${this.taskPrefix(jobId, watchPath)}${runIndex}:${path}`;
    return this.read(this.diffs, key, () => this.jobService.getRunDiff(jobId, runIndex, path, watchPath));
  }

  /** Drop completed values and detach pending reads for this task. */
  invalidate(jobId: string, watchPath: string): void {
    const prefix = this.taskPrefix(jobId, watchPath);
    for (const cache of [this.files, this.diffs]) {
      for (const key of cache.values.keys()) if (key.startsWith(prefix)) cache.values.delete(key);
      for (const key of cache.inFlight.keys()) if (key.startsWith(prefix)) cache.inFlight.delete(key);
    }
  }

  clear(): void {
    for (const cache of [this.files, this.diffs]) {
      cache.values.clear();
      cache.inFlight.clear();
    }
  }

  private taskPrefix(jobId: string, watchPath: string): string {
    return `${JSON.stringify([watchPath, jobId])}:`;
  }

  private read<T>(cache: ReadCache<T>, key: string, fetch: () => Observable<T>): Observable<T> {
    return defer(() => {
      const cached = cache.values.get(key);
      if (cached && Date.now() - cached.at < RunGitCacheService.TTL_MS) return of(cached.value);
      cache.values.delete(key);
      const pending = cache.inFlight.get(key);
      if (pending) return pending;

      const release = () => {
        if (cache.inFlight.get(key) === shared) cache.inFlight.delete(key);
      };
      const shared = defer(fetch).pipe(
        tap({
          next: (value) => {
            if (cache.inFlight.get(key) !== shared) return;
            cache.values.set(key, { value, at: Date.now() });
            if (cache.values.size > RunGitCacheService.LIMIT) {
              const oldest = cache.values.keys().next();
              if (!oldest.done) cache.values.delete(oldest.value);
            }
          },
          // Release before notifying subscribers, since an error handler can retry immediately.
          error: release,
          complete: release,
          unsubscribe: release,
        }),
        shareReplay({ bufferSize: 1, refCount: true }),
      );
      cache.inFlight.set(key, shared);
      return shared;
    });
  }
}
