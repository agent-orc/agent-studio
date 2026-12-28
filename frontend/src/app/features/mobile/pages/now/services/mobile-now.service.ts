import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { type Subscription, map, timeout } from 'rxjs';
import type { MobilePageState } from '../../../models/state-line';
import { DeviceCopyStore } from '../../../services/device-copy.store';
import { MobileScrollService } from '../../../services/mobile-scroll.service';
import { onPersonGone } from '../../../services/person';
import type { NowResponse } from '../models/now.model';

export const NOW_REFRESH_MS = 20_000;
/** Pages that only show the usage read it again after this time. */
const USAGE_FRESH_MS = 5 * 60_000;
const REQUEST_TIMEOUT_MS = 15_000;

function checked(response: NowResponse): NowResponse {
  if (!Array.isArray(response?.unavailable)) throw new Error('The answer is not the state of the Studio.');
  return response;
}

/**
 * Reads `GET /api/operator/now` every 20 seconds while the page is open and
 * visible, and at once when the person returns to it. A failed read keeps the
 * last answer, so the page can say how old it is. The first answer comes from
 * this device when it has one (AGT-5399).
 */
@Injectable({ providedIn: 'root' })
export class MobileNowService {
  private readonly http = inject(HttpClient);
  private readonly copy = inject(DeviceCopyStore);
  private readonly scroll = inject(MobileScrollService);
  private readonly responseState = signal<NowResponse | null>(null);
  private readonly failedState = signal(false);
  private readonly clockState = signal(Date.now());
  private readonly receivedAt = signal<number | null>(null);
  private readonly copyState = signal(false);
  private request: Subscription | null = null;

  readonly response = this.responseState.asReadonly();
  readonly failed = this.failedState.asReadonly();
  /** The answer comes from this device and the server has not answered yet. */
  readonly fromCopy = this.copyState.asReadonly();
  readonly pageState = computed<MobilePageState>(() => ({ at: this.receivedAt(), fromCopy: this.fromCopy(), failed: this.failed() }));
  /** The time the page shows ages against; it moves with every refresh. */
  readonly clock = this.clockState.asReadonly();

  constructor() {
    onPersonGone(() => {
      this.request?.unsubscribe();
      this.responseState.set(null);
      this.receivedAt.set(null);
      this.copyState.set(false);
      this.failedState.set(false);
    });
  }

  /** Milliseconds between the last good answer and the page's clock. */
  ageMs(): number {
    return Math.max(0, this.clock() - (this.receivedAt() ?? 0));
  }

  /** Start refreshing; returns the function that stops it. */
  watch(): () => void {
    let timer: ReturnType<typeof setInterval> | undefined;
    const follow = () => {
      clearInterval(timer);
      if (document.visibilityState === 'hidden') {
        this.request?.unsubscribe();
        return;
      }
      this.refresh();
      timer = setInterval(() => this.refresh(), NOW_REFRESH_MS);
    };
    follow();
    document.addEventListener('visibilitychange', follow);
    window.addEventListener('online', follow);
    return () => {
      clearInterval(timer);
      this.request?.unsubscribe();
      document.removeEventListener('visibilitychange', follow);
      window.removeEventListener('online', follow);
    };
  }

  /** For the usage in the page header: ask only when the last answer is older than five minutes. */
  ensure(): void {
    const at = this.receivedAt();
    if (this.request && !this.request.closed) return;
    if (at === null || this.fromCopy() || Date.now() - at > USAGE_FRESH_MS) this.refresh();
  }

  /** Ask now. A request that is still open belongs to an earlier look and is dropped. */
  refresh(): void {
    this.clockState.set(Date.now());
    this.request?.unsubscribe();
    const copied = this.response() ? null : this.showCopy();
    this.request = this.http.get<NowResponse>('/api/operator/now').pipe(timeout(REQUEST_TIMEOUT_MS), map(checked)).subscribe({
      next: response => {
        const now = Date.now();
        this.receivedAt.set(now);
        this.clockState.set(now);
        this.scroll.keep(() => this.responseState.set(response));
        this.copyState.set(false);
        this.failedState.set(false);
        void this.copy.write('now', response, now);
      },
      error: error => {
        const fail = () => {
          this.clockState.set(Date.now());
          this.failedState.set(true);
        };
        if (error instanceof HttpErrorResponse && error.status === 403) {
          this.responseState.set(null);
          this.receivedAt.set(null);
          void this.copy.remove('now');
        }
        // The copy must not appear after the error.
        if (copied) void copied.then(fail);
        else fail();
      },
    });
  }

  private async showCopy(): Promise<void> {
    const copy = await this.copy.read<NowResponse>('now');
    if (!copy || this.response()) return;
    this.responseState.set(copy.value);
    this.receivedAt.set(copy.at);
    this.copyState.set(true);
  }
}
