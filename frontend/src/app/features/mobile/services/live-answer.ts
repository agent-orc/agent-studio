import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { computed, inject, signal } from '@angular/core';
import { type Subscription, map, timeout } from 'rxjs';
import type { MobilePageState } from '../models/state-line';
import type { DeviceCopy } from './device-copy.store';
import { MobileScrollService } from './mobile-scroll.service';

export const LIVE_REFRESH_MS = 20_000;
const REQUEST_TIMEOUT_MS = 15_000;

/** Where an answer comes from, and its copy on this device. */
export interface LiveSource<T> {
  readonly url: string;
  /** Answers after which this person may not see the last answer any more. */
  readonly refusals: readonly number[];
  /** False for an answer of another shape, which counts as a failed read. */
  valid?(value: T): boolean;
  read(): Promise<DeviceCopy<T> | null>;
  write(value: T, at: number): Promise<void>;
  remove(): Promise<void>;
}

/**
 * One answer of the server that a phone page keeps fresh: read every 20
 * seconds while the page is open and visible, and at once when the person
 * returns to it. A failed read keeps the last answer, so the page can say how
 * old it is. The first answer comes from this device when it has one (AGT-5399).
 */
export abstract class LiveAnswer<T> {
  private readonly http = inject(HttpClient);
  private readonly scroll = inject(MobileScrollService);
  private readonly responseState = signal<T | null>(null);
  private readonly failedState = signal(false);
  private readonly refusedState = signal(false);
  private readonly clockState = signal(Date.now());
  private readonly receivedAt = signal<number | null>(null);
  private readonly copyState = signal(false);
  private request: Subscription | null = null;
  /** Only the latest refresh may finish a pending device read or report a failure. */
  private turn = 0;

  readonly response = this.responseState.asReadonly();
  readonly failed = this.failedState.asReadonly();
  /** The server refused the last read with one of {@link LiveSource.refusals}. */
  readonly refused = this.refusedState.asReadonly();
  /** The answer comes from this device and the server has not answered yet. */
  readonly fromCopy = this.copyState.asReadonly();
  readonly pageState = computed<MobilePageState>(() => ({ at: this.receivedAt(), fromCopy: this.fromCopy(), failed: this.failed() }));
  /** The time the page shows ages against; it moves with every refresh. */
  readonly clock = this.clockState.asReadonly();

  protected abstract source(): LiveSource<T>;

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
      timer = setInterval(() => this.refresh(), LIVE_REFRESH_MS);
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

  /** Ask only when no request is open and the last answer of the server is older than this. */
  protected refreshWhenOlder(maxAgeMs: number): void {
    const at = this.receivedAt();
    if (this.request && !this.request.closed) return;
    if (at === null || this.fromCopy() || Date.now() - at > maxAgeMs) this.refresh();
  }

  /** Ask now. A request that is still open belongs to an earlier look and is dropped. */
  refresh(): void {
    const turn = ++this.turn;
    const source = this.source();
    this.clockState.set(Date.now());
    this.request?.unsubscribe();
    const copied = this.response() ? null : this.showCopy(source, turn);
    this.request = this.http.get<T>(source.url).pipe(timeout(REQUEST_TIMEOUT_MS), map(value => {
      if (source.valid?.(value) === false) throw new Error('The answer has another shape.');
      return value;
    })).subscribe({
      next: response => {
        const now = Date.now();
        this.receivedAt.set(now);
        this.clockState.set(now);
        this.scroll.keep(() => this.responseState.set(response));
        this.copyState.set(false);
        this.failedState.set(false);
        this.refusedState.set(false);
        void source.write(response, now);
      },
      error: error => {
        const refused = error instanceof HttpErrorResponse && source.refusals.includes(error.status);
        const fail = () => {
          if (turn !== this.turn) return;
          if (refused) {
            this.responseState.set(null);
            this.receivedAt.set(null);
            this.copyState.set(false);
          }
          this.clockState.set(Date.now());
          this.refusedState.set(refused);
          this.failedState.set(true);
        };
        if (refused) void source.remove();
        // The copy must not appear after the error.
        if (copied) void copied.then(fail);
        else fail();
      },
    });
  }

  /** Drops what is shown, for another person or another source. */
  protected forget(): void {
    this.turn++;
    this.request?.unsubscribe();
    this.responseState.set(null);
    this.receivedAt.set(null);
    this.copyState.set(false);
    this.failedState.set(false);
    this.refusedState.set(false);
  }

  private async showCopy(source: LiveSource<T>, turn: number): Promise<void> {
    const copy = await source.read();
    if (!copy || turn !== this.turn || this.response()) return;
    this.responseState.set(copy.value);
    this.receivedAt.set(copy.at);
    this.copyState.set(true);
  }
}
