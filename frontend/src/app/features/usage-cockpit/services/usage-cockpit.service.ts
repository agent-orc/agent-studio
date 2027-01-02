import { HttpClient, HttpParams } from '@angular/common/http';
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { Subscription } from 'rxjs';

import { clearVisibleInterval, setVisibleInterval, type VisibleIntervalHandle } from '../../../utils/visible-interval';
import { ReadStatus, type FirstLoadRead } from '../../../utils/first-load';
import type { UsageCockpitResponse } from '../models/usage-cockpit.model';
import { ShellAccessService } from '../../../services/shell-access.service';

/** Shared refresh cadence while the page is visible (Dossier "Data contract"). */
export const USAGE_COCKPIT_REFRESH_MS = 30_000;

/**
 * One shared `GET /api/usage/cockpit` reader for footer usage and detail. Polls
 * every 30 seconds while visible, refreshes on return, keeps the last good
 * snapshot on failure (the entries turn stale from each source's own TTL) and
 * drops responses for a workspace that is no longer selected.
 */
@Injectable({ providedIn: 'root' })
export class UsageCockpitService {
  private readonly http = inject(HttpClient);
  private readonly shellAccess = inject(ShellAccessService);

  private readonly snapshotSignal = signal<UsageCockpitResponse | null>(null);
  readonly snapshot = this.snapshotSignal.asReadonly();
  private readonly status = new ReadStatus(() => this.refresh());
  /** Whether `snapshot` comes from an answer (AGT-5403). */
  readonly read: FirstLoadRead = this.status;
  readonly readFailed = computed(() => this.status.state() === 'failed');

  private workspaceId: string | null = null;
  private timer: VisibleIntervalHandle | null = null;
  private inflight: Subscription | null = null;
  private consumers = 0;
  private readonly onVisible = () => {
    if (!document.hidden) this.refresh();
  };

  /** Starts polling for the caller's lifetime. */
  connect(destroyRef: DestroyRef): void {
    if (!this.shellAccess.operator()) return;
    if (this.consumers++ === 0) {
      this.refresh();
      this.timer = setVisibleInterval(() => {
        if (!this.inflight || this.inflight.closed) this.refresh();
      }, USAGE_COCKPIT_REFRESH_MS);
      document.addEventListener('visibilitychange', this.onVisible);
    }
    destroyRef.onDestroy(() => {
      if (--this.consumers > 0) return;
      clearVisibleInterval(this.timer);
      this.timer = null;
      this.inflight?.unsubscribe();
      document.removeEventListener('visibilitychange', this.onVisible);
    });
  }

  setWorkspace(workspaceId: string | null): void {
    if (!this.shellAccess.operator()) return;
    if (workspaceId === this.workspaceId) return;
    this.workspaceId = workspaceId;
    this.snapshotSignal.set(null);
    this.status.reset();
    if (this.consumers > 0) this.refresh();
  }

  refresh(): void {
    if (!this.shellAccess.operator()) return;
    const requested = this.workspaceId;
    let params = new HttpParams();
    if (requested) params = params.set('workspaceId', requested);
    this.inflight?.unsubscribe();
    // A stalled request must eventually release the poller through the usual failure path.
    const timeout = 4 * USAGE_COCKPIT_REFRESH_MS;
    this.inflight = this.http.get<UsageCockpitResponse>('/api/usage/cockpit', { params, timeout }).subscribe({
      next: snapshot => {
        if (requested !== this.workspaceId) return;
        if (requested && snapshot.workspaceId && snapshot.workspaceId !== requested) return;
        this.snapshotSignal.set(snapshot);
        this.status.succeed();
      },
      // Keep the last good snapshot but mark it stale; a failed first read is unavailable.
      error: () => this.status.fail(),
    });
  }
}
