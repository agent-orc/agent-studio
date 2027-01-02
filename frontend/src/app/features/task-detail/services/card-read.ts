import { HttpClient } from '@angular/common/http';
import { DestroyRef, computed, effect, inject, signal, untracked, type Signal } from '@angular/core';
import { EMPTY, concat, of, switchMap, timer, type Observable, type Subscription } from 'rxjs';
import { TaskState, type TaskInfo } from '../../../models/task.model';
import { NowTickService } from '../../../services/now-tick.service';

const REPEAT_MS = 30_000;
/** An answer 202 is partial: the server still reads the repository. It is asked again this often and this many times. */
const WARMING_MS = 1_000;
const WARMING_ATTEMPTS = 30;

export interface CardRead<T> {
  readonly value: Signal<T | null>;
  readonly loadState: Signal<'idle' | 'ready' | 'error'>;
  /** Asks again at once, for a Retry or for a value the person just changed. The shown value stays until the answer. */
  refresh(): void;
}

/**
 * Reads one answer about the open card (AGT-5866) and repeats it while the card is in work. A failed
 * repeat keeps the shown value, and a partial answer stays until the full one. A null address reads nothing.
 * Call it in an injection context; it ends with its component.
 */
export function cardRead<TAnswer, T>(
  info: () => TaskInfo, address: (project: string, card: string) => string | null, pick: (answer: TAnswer) => T | null,
): CardRead<T> {
  const http = inject(HttpClient);
  const clock = inject(NowTickService).now;
  const value = signal<T | null>(null);
  const loadState = signal<'idle' | 'ready' | 'error'>('idle');
  const url = computed(() => address(encodeURIComponent(info().projectName), encodeURIComponent(info().id)));
  const beat = computed(() => {
    const state = info().state;
    return state === TaskState.Completed || state === TaskState.Archive ? state : Math.floor(clock() / REPEAT_MS);
  });
  let shownUrl: string | null = null;
  let request: Subscription | null = null;
  const ask = (from: string, attempt = 0): Observable<TAnswer> => http.get<TAnswer>(from, { observe: 'response' }).pipe(
    switchMap(response => concat(of(response.body!), response.status === 202 && attempt < WARMING_ATTEMPTS
      ? timer(WARMING_MS).pipe(switchMap(() => ask(from, attempt + 1))) : EMPTY)));

  effect(() => {
    const next = url();
    beat();
    untracked(() => {
      if (next !== shownUrl) {
        request?.unsubscribe();
        shownUrl = next;
        value.set(null);
        loadState.set('idle');
      } else if (request && !request.closed) return;
      read();
    });
  });
  const read = (): void => {
    if (shownUrl === null) return;
    request = ask(shownUrl).subscribe({
      next: answer => { value.set(pick(answer)); loadState.set('ready'); },
      error: () => loadState.set('error'),
    });
  };
  inject(DestroyRef).onDestroy(() => request?.unsubscribe());
  return { value: value.asReadonly(), loadState: loadState.asReadonly(), refresh: () => { request?.unsubscribe(); read(); } };
}
