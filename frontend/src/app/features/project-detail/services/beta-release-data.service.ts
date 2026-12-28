import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, catchError, map, of, startWith } from 'rxjs';
import { isBetaReleaseView, type BetaReleaseView } from '../state/beta-release.model';
import type { DeployPanel } from '../state/deploy-area.model';
import { serverMessage } from './project-deploy-data.service';

/** Reads the Beta release of a project and sends the Owner's two actions (AGT-5572). */
@Injectable({ providedIn: 'root' })
export class BetaReleaseDataService {
  private readonly http = inject(HttpClient);

  /** 204, 404 and a body that is no view all mean: this project has no Beta and Master to show. */
  view(project: string): Observable<DeployPanel<BetaReleaseView>> {
    return this.http.get<unknown>(this.url(project, 'beta-release')).pipe(
      map(value => (isBetaReleaseView(value) ? { status: 'ready', value } : { status: 'unavailable' }) as DeployPanel<BetaReleaseView>),
      catchError((error: unknown) => of<DeployPanel<BetaReleaseView>>(
        error instanceof HttpErrorResponse && error.status === 404
          ? { status: 'unavailable' }
          : { status: 'error', message: serverMessage(error) ?? 'The release to Master could not be loaded.' })),
      startWith<DeployPanel<BetaReleaseView>>({ status: 'loading' }),
    );
  }

  release(project: string, releaseId: string): Observable<unknown> {
    return this.http.post(this.url(project, 'beta-release'), { releaseId });
  }

  /** Sends only the hold, so a class or setting changed elsewhere stays as it is. */
  hold(project: string, holdAutomatic: boolean): Observable<unknown> {
    return this.http.put(this.url(project, 'settings'), { holdAutomatic });
  }

  private url(project: string, route: string): string {
    return `/api/projects/${encodeURIComponent(project)}/deploy/${route}`;
  }
}
