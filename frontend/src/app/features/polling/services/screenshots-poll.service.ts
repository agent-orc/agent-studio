import { Injectable, inject, signal } from '@angular/core';
import { Observable } from 'rxjs';
import type { TaskScreenshot, TaskScreenshotsResponse } from '../../../features/screenshots';
import { TaskService } from '../../../services/task.service';
import { TaskBackgroundPoller } from './task-background-poller';

/**
 * Polls the per-job screenshot listing (`/api/tasks/{id}/screenshots`)
 * on a slow cadence (10 s). Screenshots only appear when a Playwright
 * spec or an agent script writes a new file to `<job>/results/`, so a
 * shorter cadence would burn requests for nothing; the file system is
 * cheap on the backend, so 10 s is a comfortable trade.
 */
@Injectable()
export class ScreenshotsPollService extends TaskBackgroundPoller<TaskScreenshotsResponse | null> {
  private readonly jobService = inject(TaskService);

  protected readonly intervalMs = 10_000;

  /** An unchanged answer keeps the array, so the conversation is not rebuilt. */
  readonly screenshots = signal<TaskScreenshot[]>([], {
    equal: (a, b) => JSON.stringify(a) === JSON.stringify(b),
  });
  readonly loadError = signal(false);
  readonly count = signal<number | undefined>(undefined);
  private countedKey: string | null = null;

  /** Preserve a known count across tab switches, never across cards. */
  override prepareTask(key: string | null): void {
    super.prepareTask(key);
    if (this.countedKey === key) return;
    this.countedKey = key;
    this.count.set(undefined);
  }


  protected fetch(jobId: string, watchPath: string): Observable<TaskScreenshotsResponse | null> {
    return this.jobService.getJobScreenshots(jobId, watchPath);
  }

  protected applyResponse(res: TaskScreenshotsResponse | null): void {
    this.loadError.set(false);
    this.screenshots.set(res?.screenshots ?? []);
    this.count.set(res?.screenshots?.length);
  }

  protected override onError(): void { this.loadError.set(true); }

  protected clearValue(): void {
    this.loadError.set(false);
    this.screenshots.set([]);
  }
}
