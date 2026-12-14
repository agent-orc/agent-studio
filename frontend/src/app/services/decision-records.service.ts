import { HttpClient, HttpParams } from '@angular/common/http';
import { computed, inject, Injectable, type Signal } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import type { WorkbenchDocument } from '../models/project-docs.model';
import { catchError, map, of, switchMap } from 'rxjs';
import { decisionRecordUrl, type DecisionCost, type DecisionRecord } from '../features/decision-records/decision-record';

@Injectable({ providedIn: 'root' })
export class DecisionRecordsService {
  private readonly http = inject(HttpClient);

  read(id: string) {
    return this.http.get<DecisionRecord>(decisionRecordUrl(id)).pipe(catchError(() => of(null)));
  }

  /** Making, waiting and consequence cost of one decision; null when the ledger is unavailable (AGT-5028). */
  cost(id: string) {
    return this.http.get<DecisionCost>(decisionRecordUrl(id) + '/cost').pipe(catchError(() => of(null)));
  }

  citing(kind: 'document' | 'rule' | 'note', key: string, project: string | null) {
    let params = new HttpParams().set('kind', kind).set('key', key);
    if (project) params = params.set('project', project);
    return this.http.get<Pick<DecisionRecord, 'id' | 'question'>[]>('/api/decision-records/citations', { params })
      .pipe(catchError(() => of(null)));
  }

  dossierGate(document: Signal<WorkbenchDocument | null>, project: Signal<string>) {
    return toSignal(toObservable(computed(() => ({ document: document(), project: project() }))).pipe(
      switchMap(({ document: value, project: scope }) => {
        const operation = value?.workbench.decision?.operationId;
        if (!value || !operation) return of(null);
        return this.forDossier(scope, value.workbench.entryPath, operation).pipe(
          map(records => records.find(record => record.places?.dossierEntries.some(place =>
            place.kind === 'gate' && place.entryId === operation)) ?? null));
      }),
    ));
  }

  forDossier(project: string, path: string, entryId?: string) {
    let params = new HttpParams().set('place', 'dossier').set('key', path).set('project', project);
    if (entryId) params = params.set('entryId', entryId);
    return this.http.get<DecisionRecord[]>('/api/decision-records', { params }).pipe(catchError(() => of([])));
  }
}
