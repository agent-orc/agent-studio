import { HttpClient, HttpEventType, type HttpInterceptorFn } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, catchError, defer, map, shareReplay, tap, throwError } from 'rxjs';

/** A page mounts its cards one after the other; within this time they share one answer. */
const SHARED_FOR_MS = 10_000;

/**
 * The settings of one project, read once for all cards of a page (AGT-5641).
 * Any change of a project drops the shared answer, so a card that reads after
 * a save gets the saved value.
 */
@Injectable({ providedIn: 'root' })
export class ProjectSettingsReads {
  private readonly http = inject(HttpClient);
  private readonly shared = new Map<string, { at: number; answer: Observable<Record<string, unknown>> }>();

  /** The project's entry of `GET /api/projects/settings`; undefined when the project has none. */
  read<T>(projectName: string): Observable<T | undefined> {
    return defer(() => this.answer(projectName)).pipe(map(all => {
      const key = Object.keys(all ?? {}).find(name => name.toLowerCase() === projectName.toLowerCase());
      return key === undefined ? undefined : all[key] as T;
    }));
  }

  invalidate(): void {
    this.shared.clear();
  }

  private answer(projectName: string): Observable<Record<string, unknown>> {
    const held = this.shared.get(projectName);
    if (held && Date.now() - held.at < SHARED_FOR_MS) return held.answer;
    const answer = this.http.get<Record<string, unknown>>('/api/projects/settings', { params: { project: projectName } }).pipe(
      catchError((error: unknown) => {
        // A failed read is not shared with the next card.
        if (this.shared.get(projectName)?.answer === answer) this.shared.delete(projectName);
        return throwError(() => error);
      }),
      shareReplay({ bufferSize: 1, refCount: false }),
    );
    this.shared.set(projectName, { at: Date.now(), answer });
    return answer;
  }
}

/** Drops the shared settings when a write to a project starts, and again before its caller sees the answer. */
export const projectSettingsInterceptor: HttpInterceptorFn = (request, next) => {
  if (request.method === 'GET' || request.method === 'HEAD' || !/^\/api\/(?:v1\/)?projects(?:\/|$)/.test(request.url)) return next(request);
  const reads = inject(ProjectSettingsReads);
  reads.invalidate();
  return next(request).pipe(tap({
    next: event => { if (event.type === HttpEventType.Response) reads.invalidate(); },
    error: () => reads.invalidate(),
  }));
};
