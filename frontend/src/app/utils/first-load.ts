import { DestroyRef, computed, inject, signal, type Signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { EMPTY, Subject, catchError, interval, merge, of, startWith, switchMap, tap, type Observable } from 'rxjs';

/**
 * First state of a server read (AGT-5403). A page states a number, a list or
 * an "empty" sentence only from an answer, so the store says which one it has.
 */
export type FirstLoadState = 'not-loaded' | 'loaded' | 'failed';

export interface FirstLoadRead {
  readonly state: Signal<FirstLoadState>;
  /** Time of the last answer in epoch ms; null while there is no value to show. A failed read keeps it. */
  readonly loadedAt: Signal<number | null>;
  /** Read again after a failure. */
  retry(): void;
}

/** The state a store keeps beside its value. */
export class ReadStatus implements FirstLoadRead {
  private readonly stateSignal = signal<FirstLoadState>('not-loaded');
  private readonly loadedAtSignal = signal<number | null>(null);
  readonly state = this.stateSignal.asReadonly();
  readonly loadedAt = this.loadedAtSignal.asReadonly();

  constructor(private readonly readAgain: () => void) {}

  succeed(): void {
    this.stateSignal.set('loaded');
    this.loadedAtSignal.set(Date.now());
  }

  /** The value of an earlier answer, if any, stays valid as of `loadedAt`. */
  fail(): void {
    this.stateSignal.set('failed');
  }

  /** The store dropped its value, for example for another workspace. */
  reset(): void {
    this.stateSignal.set('not-loaded');
    this.loadedAtSignal.set(null);
  }

  retry(): void {
    if (this.loadedAtSignal() === null) this.stateSignal.set('not-loaded');
    this.readAgain();
  }
}

/** A read together with its last value. */
export interface FirstLoadValue<T> extends FirstLoadRead {
  readonly value: Signal<T | null>;
}

/**
 * Read for the caller's lifetime; call in an injection context. A failure
 * keeps the last value, and `retry` subscribes to the source again. With
 * `everyMs` the source is read again on that cadence.
 */
export function firstLoad<T>(source: Observable<T>, everyMs?: number): FirstLoadValue<T> {
  const destroyRef = inject(DestroyRef);
  const value = signal<T | null>(null);
  const again = new Subject<void>();
  const status = new ReadStatus(() => again.next());
  again.pipe(
    startWith(undefined),
    switchMap(() => everyMs ? merge(of(0), interval(everyMs)) : of(0)),
    switchMap(() => source.pipe(
      tap(next => {
        value.set(next);
        status.succeed();
      }),
      catchError(() => {
        status.fail();
        return EMPTY;
      }),
    )),
    takeUntilDestroyed(destroyRef),
  ).subscribe();
  return { state: status.state, loadedAt: status.loadedAt, value: value.asReadonly(), retry: () => status.retry() };
}

/** One figure from several reads: it is known when every read has a value, and as old as the oldest. */
export function combineReads(...reads: readonly FirstLoadRead[]): FirstLoadRead {
  const failedWithoutValue = () => reads.some(read => read.state() === 'failed' && read.loadedAt() === null);
  const pending = () => reads.some(read => read.loadedAt() === null);
  return derivedRead(
    () => failedWithoutValue() ? 'failed'
      : pending() ? 'not-loaded'
        : reads.some(read => read.state() === 'failed') ? 'failed' : 'loaded',
    () => pending() ? null : Math.min(...reads.map(read => read.loadedAt()!)),
    () => reads.filter(read => read.state() === 'failed').forEach(read => read.retry()),
  );
}

/**
 * `figure` that also needs `scope` to have settled, so a number does not
 * change right after it appears. A failed `scope` does not hide the figure.
 */
export function settledBy(figure: FirstLoadRead, scope: FirstLoadRead): FirstLoadRead {
  const waiting = () => scope.state() === 'not-loaded' && !(figure.state() === 'failed' && figure.loadedAt() === null);
  return derivedRead(
    () => waiting() ? 'not-loaded' : figure.state(),
    () => waiting() ? null : figure.loadedAt(),
    () => [figure, scope].filter(read => read.state() === 'failed').forEach(read => read.retry()),
  );
}

/** ISO time of the oldest value still shown after a failed refresh, or null while every shown value is current. */
export function staleSince(reads: readonly FirstLoadRead[]): string | null {
  const times = reads.flatMap(read => read.state() === 'failed' ? read.loadedAt() ?? [] : []);
  return times.length ? new Date(Math.min(...times)).toISOString() : null;
}

function derivedRead(state: () => FirstLoadState, loadedAt: () => number | null, retry: () => void): FirstLoadRead {
  return { state: computed(state), loadedAt: computed(loadedAt), retry };
}
