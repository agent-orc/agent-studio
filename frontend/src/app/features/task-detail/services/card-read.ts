import { HttpClient } from '@angular/common/http';
import { DestroyRef, computed, effect, inject, signal, untracked, type Signal } from '@angular/core';
import type { Subscription } from 'rxjs';
import { TaskState, type TaskInfo } from '../../../models/task.model';
import { NowTickService } from '../../../services/now-tick.service';

const REPEAT_MS = 30_000;

export interface CardRead<T> {
  readonly value: Signal<T | null>;
  readonly loadState: Signal<'idle' | 'ready' | 'error'>;
}

/**
 * Reads one answer about the open card (AGT-5866) and repeats it while the card is in work. A failed
 * repeat keeps the shown value. Call it in an injection context; it ends with its component.
 */
export function cardRead<TAnswer, T>(
  info: () => TaskInfo, address: (project: string, card: string) => string, pick: (answer: TAnswer) => T | null,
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
  let shownUrl = '';
  let request: Subscription | null = null;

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
      request = http.get<TAnswer>(next).subscribe({
        next: answer => { value.set(pick(answer)); loadState.set('ready'); },
        error: () => loadState.set('error'),
      });
    });
  });
  inject(DestroyRef).onDestroy(() => request?.unsubscribe());
  return { value: value.asReadonly(), loadState: loadState.asReadonly() };
}
