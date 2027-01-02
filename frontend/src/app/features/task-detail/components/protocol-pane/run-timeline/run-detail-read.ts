import { signal } from '@angular/core';
import type { Observable, Subscription } from 'rxjs';

/** Cache successful reads across timeline polls. Only the visible run owns the pending request. */
export class RunDetailRead<T> {
  readonly byRun = signal(new Map<number, T>());
  readonly state = signal<'idle' | 'loading' | 'loaded' | 'error'>('idle');
  readonly error = signal<string | null>(null);
  private request?: Subscription;

  constructor(private readonly fallbackError: string) {}

  load(index: number, source: Observable<T>): void {
    this.cancel();
    if (this.byRun().has(index)) {
      this.state.set('loaded');
      return;
    }

    this.state.set('loading');
    this.request = source.subscribe({
      next: value => {
        this.byRun.update(cache => new Map(cache).set(index, value));
        this.state.set('loaded');
      },
      error: err => {
        this.error.set(err?.error?.error || err?.message || this.fallbackError);
        this.state.set('error');
      },
    });
  }

  cancel(): void {
    this.request?.unsubscribe();
    this.state.set('idle');
    this.error.set(null);
  }

  clear(): void {
    this.cancel();
    this.byRun.set(new Map());
  }
}
