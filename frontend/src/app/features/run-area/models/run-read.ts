import type { Signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, map, of, scan, switchMap, type Observable } from 'rxjs';

/**
 * One read of an existing API for a Run page: loading, its value, or failed. `staleSince` is set when
 * a later refresh failed: `value` is the last one read, at that ISO time.
 */
export type RunRead<T> = { readonly state: 'loading' }
  | { readonly state: 'ok'; readonly value: T; readonly staleSince?: string }
  | { readonly state: 'failed' };

/** Read once for the caller's lifetime; call in an injection context. */
export function runRead<T>(source: Observable<T>): Signal<RunRead<T>> {
  return toSignal(source.pipe(
    map((value): RunRead<T> => ({ state: 'ok', value })),
    catchError(() => of<RunRead<T>>({ state: 'failed' })),
  ), { initialValue: { state: 'loading' } });
}

/**
 * Read again on each trigger. A refresh keeps the last value while it runs and when it fails; only a
 * read that never succeeded is `failed`. Call in an injection context.
 */
export function refreshingRead<T>(trigger: Observable<unknown>, source: Observable<T>): Signal<RunRead<T>> {
  return toSignal(trigger.pipe(
    switchMap(() => source.pipe(
      map(value => ({ value, at: new Date().toISOString() })),
      catchError(() => of(null)),
    )),
    scan((last: { read: RunRead<T>; at: string }, next) => {
      if (next) return { read: { state: 'ok' as const, value: next.value }, at: next.at };
      return { ...last, read: last.read.state === 'ok' ? { ...last.read, staleSince: last.at } : { state: 'failed' as const } };
    }, { read: { state: 'loading' }, at: '' }),
    map(({ read }) => read),
  ), { initialValue: { state: 'loading' } });
}

/** The oldest `staleSince` of the reads, or null while every read is current. */
export function staleSince(reads: readonly RunRead<unknown>[]): string | null {
  return reads.flatMap(read => read.state === 'ok' && read.staleSince ? [read.staleSince] : []).sort()[0] ?? null;
}

/** The value of a finished read, else null. */
export function readValue<T>(read: RunRead<T>): T | null {
  return read.state === 'ok' ? read.value : null;
}
