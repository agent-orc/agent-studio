import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, catchError, map, of, startWith } from 'rxjs';
import type { DeployPanel } from '../state/deploy-area.model';
import { isQuickChangeFigureView, type QuickChangeFigureView } from '../state/quick-change-figure.model';
import { serverMessage } from './project-deploy-data.service';

/** Reads how sure the live versions of a project are (AGT-5585). */
@Injectable({ providedIn: 'root' })
export class QuickChangeFigureDataService {
  private readonly http = inject(HttpClient);

  /** 404 and a body that is no figure both mean: nothing to show, for example from an older server. */
  view(project: string): Observable<DeployPanel<QuickChangeFigureView>> {
    return this.http.get<unknown>(`/api/projects/${encodeURIComponent(project)}/deploy/quick-changes/figure`).pipe(
      map(value => (isQuickChangeFigureView(value) ? { status: 'ready', value } : { status: 'unavailable' }) as DeployPanel<QuickChangeFigureView>),
      catchError((error: unknown) => of<DeployPanel<QuickChangeFigureView>>(
        error instanceof HttpErrorResponse && error.status === 404
          ? { status: 'unavailable' }
          : { status: 'error', message: serverMessage(error) ?? 'The figure could not be loaded.' })),
      startWith<DeployPanel<QuickChangeFigureView>>({ status: 'loading' }),
    );
  }
}
