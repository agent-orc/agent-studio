import { HttpClient } from '@angular/common/http';
import { DestroyRef, inject, Injectable, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { catchError, EMPTY, exhaustMap, map, timeout, timer } from 'rxjs';

@Injectable({ providedIn: 'root' })
export class ServerRestartService {
  private readonly http = inject(HttpClient);

  private readonly destroy = inject(DestroyRef);
  private readonly restarting = signal(false);
  readonly visible = this.restarting.asReadonly();

  /** The app root owns the poll. Offline banners only read the shared notice. */
  start(): void {
    timer(0, 5000).pipe(
      exhaustMap(() => this.http.get<{ restarting: boolean }>('/api/system/restart').pipe(
        timeout(4000),
        map(reply => reply.restarting),
        // Keep the last notice while the API is away.
        catchError(() => EMPTY),
      )),
      takeUntilDestroyed(this.destroy),
    ).subscribe(restarting => this.restarting.set(restarting));
  }
}
