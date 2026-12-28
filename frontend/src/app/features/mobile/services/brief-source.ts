import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { computed, inject, signal } from '@angular/core';
import { firstValueFrom, timeout } from 'rxjs';
import { connectionLost } from '../../../services/server-connection.service';
import type { MobilePageState } from '../models/state-line';
import { DeviceCopyStore, type DeviceCopyKey } from './device-copy.store';
import { MobileScrollService } from './mobile-scroll.service';
import { onPersonGone } from './person';

/** The ages on the page move once a minute. */
const CLOCK_MS = 60_000;
const REQUEST_TIMEOUT_MS = 15_000;

export interface BriefSourceOptions<T> {
  readonly address: string;
  /** The entry of the copy on this device. */
  readonly copy: DeviceCopyKey;
  /** An answer of this age is read again while a page is open. */
  readonly refreshMs: number;
  /** The answer, or null when the server sent something else. */
  readonly parse: (value: unknown) => T | null;
}

/**
 * One answer of the server that several phone pages share. The first one comes
 * from this device when it has one; a failed read keeps the last answer.
 */
export abstract class BriefSource<T> {
  protected readonly http = inject(HttpClient);
  private readonly copy = inject(DeviceCopyStore);
  private readonly scroll = inject(MobileScrollService);
  private readonly answer = signal<T | null>(null);
  /** `absent`: this person or this server has no such answer. */
  protected readonly failure = signal<'error' | 'offline' | 'absent' | null>(null);
  private readonly readAt = signal<number | null>(null);
  private readonly fromCopy = signal(false);
  private readonly clockState = signal(Date.now());
  protected reading: Promise<void> | null = null;
  /** Counts how often the answer was forgotten, so a read that started before has no effect. */
  private turn = 0;

  readonly brief = this.answer.asReadonly();
  readonly clock = this.clockState.asReadonly();
  /** A read that failed keeps an earlier answer on the screen. */
  readonly state = computed(() => this.answer() ? 'ready' : this.failure() ?? 'loading');
  readonly pageState = computed<MobilePageState>(() => ({ at: this.readAt(), fromCopy: this.fromCopy(), failed: this.failure() !== null }));

  protected constructor(private readonly options: BriefSourceOptions<T>) {
    onPersonGone(() => {
      ++this.turn;
      this.reading = null;
      this.show(null, null, false);
      this.failure.set(null);
    });
  }

  /** Keeps the answer fresh while a page is open and visible; returns the function that stops it. */
  watch(): () => void {
    let timer: ReturnType<typeof setInterval> | undefined;
    const follow = () => {
      clearInterval(timer);
      if (document.visibilityState === 'hidden') return;
      this.refreshOld();
      timer = setInterval(() => this.refreshOld(), CLOCK_MS);
    };
    follow();
    document.addEventListener('visibilitychange', follow);
    return () => {
      clearInterval(timer);
      document.removeEventListener('visibilitychange', follow);
    };
  }

  /** Ask now; a read that is still running answers every caller. */
  load(): Promise<void> {
    if (this.reading) return this.reading;
    const reading = this.read(this.turn).finally(() => { if (this.reading === reading) this.reading = null; });
    return this.reading = reading;
  }

  private refreshOld(): void {
    this.clockState.set(Date.now());
    const at = this.readAt();
    if (at === null || this.fromCopy() || this.failure() !== null || Date.now() - at >= this.options.refreshMs) void this.load();
  }

  private async read(turn: number): Promise<void> {
    if (!this.answer()) this.failure.set(null);
    const request = firstValueFrom(this.http.get<unknown>(this.options.address).pipe(timeout(REQUEST_TIMEOUT_MS)));
    const copied = this.answer() ? null : this.showCopy(turn);
    try {
      const brief = this.options.parse(await request);
      if (!brief) throw new Error(`${this.options.address} sent no brief.`);
      if (turn !== this.turn) return;
      const now = Date.now();
      this.scroll.keep(() => this.show(brief, now, false));
      this.failure.set(null);
      void this.copy.write(this.options.copy, brief, now);
    } catch (error: unknown) {
      // The copy must not appear after the error.
      await copied;
      if (turn !== this.turn) return;
      const absent = error instanceof HttpErrorResponse && [403, 404].includes(error.status);
      if (absent) {
        this.show(null, null, false);
        void this.copy.remove(this.options.copy);
      }
      this.failure.set(absent ? 'absent' : connectionLost(error) ? 'offline' : 'error');
    }
    this.clockState.set(Date.now());
  }

  private show(brief: T | null, at: number | null, fromCopy: boolean): void {
    this.answer.set(brief);
    this.readAt.set(at);
    this.fromCopy.set(fromCopy);
  }

  private async showCopy(turn: number): Promise<void> {
    const copy = await this.copy.read<T>(this.options.copy);
    if (copy && turn === this.turn && !this.answer()) this.show(copy.value, copy.at, true);
  }
}
