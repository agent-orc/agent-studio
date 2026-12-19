import type { Signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, map, of, type Observable } from 'rxjs';

/** One read of an existing API for a Run page: loading, its value, or failed. */
export type RunRead<T> = { readonly state: 'loading' } | { readonly state: 'ok'; readonly value: T } | { readonly state: 'failed' };

/** Read once for the caller's lifetime; call in an injection context. */
export function runRead<T>(source: Observable<T>): Signal<RunRead<T>> {
  return toSignal(source.pipe(
    map((value): RunRead<T> => ({ state: 'ok', value })),
    catchError(() => of<RunRead<T>>({ state: 'failed' })),
  ), { initialValue: { state: 'loading' } });
}

/** The value of a finished read, else null. */
export function readValue<T>(read: RunRead<T>): T | null {
  return read.state === 'ok' ? read.value : null;
}
