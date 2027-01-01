import type { DailyUseResponse, DailyPeriod } from '../models/daily-use.model';
import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import type { Observable } from 'rxjs';
import type {
  CycleTimeWindow,
  ProjectCycleTimeResponse,
  ProjectCycleTimeTaskResponse,
} from '../models/project-cycle-time.model';
import type {
  ProjectRunTimeCardsResponse,
  ProjectRunTimeDocsOnlyResponse,
  ProjectRunTimeResponse,
  ProjectRunTimeTaskResponse,
} from '../models/project-run-time.model';

/**
 * Reads the per-project cycle-time projection. One GET per (project, window);
 * the backend memoises per-task rows, so re-requests are cheap. Per-task
 * transition lists are fetched on demand through the per-task endpoint so the
 * list payload stays bounded.
 */
@Injectable({ providedIn: 'root' })
export class ProjectCycleTimeService {
  private readonly http = inject(HttpClient);
  private readonly baseUrl = '/api';

  load(projectName: string, window: CycleTimeWindow, includeTransitions = false): Observable<ProjectCycleTimeResponse> {
    let params = new HttpParams().set('window', window);
    if (includeTransitions) params = params.set('detail', 'transitions');
    return this.http.get<ProjectCycleTimeResponse>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/cycle-time`,
      { params },
    );
  }

  /** Run-time report: aggregates over stored attempt breakdowns; the backend never parses logs for it. */
  loadDailyUse(period: DailyPeriod): Observable<DailyUseResponse> {
    return this.http.get<DailyUseResponse>(`${this.baseUrl}/cycle-time/run-time/daily-use`, { params: { period } });
  }

  loadRunTime(projectName: string, window: CycleTimeWindow): Observable<ProjectRunTimeResponse> {
    return this.http.get<ProjectRunTimeResponse>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/cycle-time/run-time`,
      { params: new HttpParams().set('window', window) },
    );
  }

  /** Builds per completed card by stage, and each card's run time next to its cycle-time waits. */
  loadRunTimeCards(projectName: string, window: CycleTimeWindow): Observable<ProjectRunTimeCardsResponse> {
    return this.http.get<ProjectRunTimeCardsResponse>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/cycle-time/run-time/cards`,
      { params: new HttpParams().set('window', window) },
    );
  }

  /** The newest accepted documentation-only cards of the window and where their time goes (AGT-4771). */
  loadRunTimeDocsOnly(projectName: string, window: CycleTimeWindow, limit = 20): Observable<ProjectRunTimeDocsOnlyResponse> {
    return this.http.get<ProjectRunTimeDocsOnlyResponse>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/cycle-time/run-time/docs-only`,
      { params: new HttpParams().set('window', window).set('limit', limit) },
    );
  }

  /** Stored run-time breakdowns of one card's attempts, newest first. */
  loadRunTimeTask(projectName: string, taskKey: string): Observable<ProjectRunTimeTaskResponse> {
    return this.http.get<ProjectRunTimeTaskResponse>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/cycle-time/run-time/tasks/${encodeURIComponent(taskKey)}`,
    );
  }

  loadTask(projectName: string, taskKey: string): Observable<ProjectCycleTimeTaskResponse> {
    return this.http.get<ProjectCycleTimeTaskResponse>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/cycle-time/tasks/${encodeURIComponent(taskKey)}`,
    );
  }
}
