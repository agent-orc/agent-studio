import { HttpClient } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, EMPTY, exhaustMap, map, timeout, timer } from 'rxjs';

@Injectable({ providedIn: 'root' })
export class ServerRestartService {
  private readonly http = inject(HttpClient);

  readonly visible = toSignal(timer(0, 5000).pipe(
    exhaustMap(() => this.http.get<{ restarting: boolean }>('/api/system/restart').pipe(
      timeout(4000),
      map(reply => reply.restarting),
      // Keep the last notice while the API is away.
      catchError(() => EMPTY),
    )),
  ), { initialValue: false });
}
