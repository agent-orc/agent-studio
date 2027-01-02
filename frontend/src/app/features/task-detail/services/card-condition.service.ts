import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import type { Observable } from 'rxjs';
import type { CardConditions } from '../../../models/card-team.model';
import type { TaskInfo } from '../../../models/task.model';

/** Stores the later check of an acceptance condition that a review left open (AGT-5870). */
@Injectable({ providedIn: 'root' })
export class CardConditionService {
  private readonly http = inject(HttpClient);

  /** @param attemptId The review whose answer the person saw; the server refuses an older one. */
  check(info: TaskInfo, attemptId: string, number: number, reason: string): Observable<CardConditions> {
    return this.http.post<CardConditions>(`/api/tasks/${encodeURIComponent(info.id)}/conditions/check`, { attemptId, number, reason },
      { params: new HttpParams().set('project', info.projectName) });
  }
}
