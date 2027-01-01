import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import type { Observable } from 'rxjs';
import type { ImprovementCardsResponse, ImprovementLossList, MissedFaultList } from '../models/improvements.model';

/** Reads the stored results of the improvement loop. Nothing here writes or polls. */
@Injectable({ providedIn: 'root' })
export class ImprovementsService {
  private readonly http = inject(HttpClient);

  losses(projectName: string): Observable<ImprovementLossList> {
    return this.http.get<ImprovementLossList>(`${this.base(projectName)}/losses`);
  }

  cards(projectName: string): Observable<ImprovementCardsResponse> {
    return this.http.get<ImprovementCardsResponse>(this.base(projectName));
  }

  missedFaults(projectName: string): Observable<MissedFaultList> {
    return this.http.get<MissedFaultList>(`${this.base(projectName)}/missed-faults`);
  }

  private base(projectName: string): string {
    return `/api/projects/${encodeURIComponent(projectName)}/improvements`;
  }
}
