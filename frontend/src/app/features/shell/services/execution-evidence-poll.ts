import type { DestroyRef } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import {
  EMPTY, type Observable, catchError, distinctUntilChanged, exhaustMap, fromEvent, map, of, startWith,
  switchMap, timeout, timer,
} from 'rxjs';

const REQUEST_TIMEOUT_MS = 10_000;

type Read<T> = { value: T; failed: false } | { value: null; failed: true };

export function readExecutionEvidence<T>(request: Observable<T>): Observable<Read<T>> {
  return request.pipe(
    timeout({ first: REQUEST_TIMEOUT_MS }),
    map(value => ({ value, failed: false as const })),
    catchError(() => of({ value: null, failed: true as const })),
  );
}

export function pollExecutionEvidence<T>(document: Document, destroy: DestroyRef, intervalMs: number,
  request: () => Observable<T>): Observable<T> {
  let lastStarted = Number.NEGATIVE_INFINITY;
  return fromEvent(document, 'visibilitychange').pipe(
    startWith(null),
    map(() => document.visibilityState !== 'hidden'),
    distinctUntilChanged(),
    switchMap(visible => visible ? timer(Math.max(0, lastStarted + intervalMs - performance.now()), intervalMs).pipe(
      exhaustMap(() => {
        lastStarted = performance.now();
        return request();
      }),
    ) : EMPTY),
    takeUntilDestroyed(destroy),
  );
}
