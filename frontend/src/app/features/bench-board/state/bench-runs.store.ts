import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import type { Subscription } from 'rxjs';
import type { BenchRun } from '../models/bench-run';

/**
 * Benchmark board state (AGT-5182): every run from `GET /api/bench/runs`,
 * newest first as the API lists them, and the two runs picked for the side
 * by side comparison. Picking a third run drops the older pick.
 */
@Injectable({ providedIn: 'root' })
export class BenchRunsStore {
  private readonly http = inject(HttpClient);
  private request: Subscription | null = null;

  /** Null before the first answer. */
  readonly runs = signal<readonly BenchRun[] | null>(null);
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);
  private readonly picked = signal<readonly string[]>([]);

  /** The picked run ids that still exist, oldest pick first. */
  readonly selection = computed(() => {
    const ids = new Set((this.runs() ?? []).map(run => run.id));
    return this.picked().filter(id => ids.has(id));
  });
  readonly comparison = computed<readonly [BenchRun, BenchRun] | null>(() => {
    const [left, right] = this.selection().map(id => this.runs()!.find(run => run.id === id)!);
    return left && right ? [left, right] : null;
  });

  reload(): void {
    this.request?.unsubscribe();
    this.loading.set(true);
    this.request = this.http.get<BenchRun[]>('/api/bench/runs').subscribe({
      next: runs => {
        this.runs.set(runs ?? []);
        this.error.set(null);
        this.loading.set(false);
      },
      error: (failure: HttpErrorResponse) => {
        this.error.set(failure.status === 403
          ? 'Benchmark runs are for owner and operator sessions.'
          : `Could not read the benchmark runs (HTTP ${failure.status || 'offline'}).`);
        this.loading.set(false);
      },
    });
  }

  toggle(id: string): void {
    const current = this.selection();
    if (current.includes(id)) this.picked.set(current.filter(entry => entry !== id));
    else this.picked.set([...current, id].slice(-2));
  }

  clearSelection(): void {
    this.picked.set([]);
  }
}
