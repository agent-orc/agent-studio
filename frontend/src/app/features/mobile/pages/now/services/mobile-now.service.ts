import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { type Subscription, timeout } from 'rxjs';
import type { NowResponse } from '../models/now.model';

export const NOW_REFRESH_MS = 20_000;
const REQUEST_TIMEOUT_MS = 15_000;

/**
 * Reads `GET /api/operator/now` every 20 seconds while the page is open and
 * visible, and at once when the person returns to it. A failed read keeps the
 * last answer, so the page can say how old it is.
 */
@Injectable({ providedIn: 'root' })
export class MobileNowService {
  private readonly http = inject(HttpClient);
  private readonly responseState = signal<NowResponse | null>(null);
  private readonly failedState = signal(false);
  private readonly clockState = signal(Date.now());
  private receivedAt = 0;
  private request: Subscription | null = null;

  readonly response = this.responseState.asReadonly();
  readonly failed = this.failedState.asReadonly();
  /** The time the page shows ages against; it moves with every refresh. */
  readonly clock = this.clockState.asReadonly();

  /** Milliseconds between the last good answer and the page's clock. */
  ageMs(): number {
    return Math.max(0, this.clock() - this.receivedAt);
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

  /** Ask now. A request that is still open belongs to an earlier look and is dropped. */
  refresh(): void {
    this.clockState.set(Date.now());
    this.request?.unsubscribe();
    this.request = this.http.get<NowResponse>('/api/operator/now').pipe(timeout(REQUEST_TIMEOUT_MS)).subscribe({
      next: response => {
        this.receivedAt = Date.now();
        this.clockState.set(this.receivedAt);
        this.responseState.set(response);
        this.failedState.set(false);
      },
      error: () => {
        this.clockState.set(Date.now());
        this.failedState.set(true);
      },
    });
  }
}
