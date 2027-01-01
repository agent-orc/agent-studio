import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import type { GoalCostAccount, GoalDecision, GoalJournalPage, GoalList, GoalStatus, GoalTeam, GoalView, GoalWriteResult } from '../models/project-goals.model';

/** A lifecycle move of a goal; `pausedUntil` only when pausing an Outcome. */
export interface GoalMove { to: string; reason: string; pausedUntil?: string; expectedRevision?: string }

@Injectable({ providedIn: 'root' })
export class ProjectGoalsService {
  private readonly http = inject(HttpClient);

  list(project: string) {
    return this.http.get<GoalList>(`/api/projects/${encodeURIComponent(project)}/goals`);
  }

  get(project: string, key: string) {
    return this.http.get<GoalView>(this.goalUrl(project, key));
  }

  status(project: string, key: string) {
    return this.http.get<GoalStatus>(`${this.goalUrl(project, key)}/status`);
  }

  /** Readable decision records naming the goal, newest effective step first. */
  decisions(project: string, key: string) {
    return this.http.get<GoalDecision[]>(`${this.goalUrl(project, key)}/decisions`);
  }

  /** One journal page, newest first (AGT-5284); `before` is the previous page's `nextBefore`. */
  journal(project: string, key: string, before: string | null, limit: number) {
    const params: Record<string, string> = { limit: String(limit) };
    if (before) params['before'] = before;
    return this.http.get<GoalJournalPage>(`${this.goalUrl(project, key)}/journal`, { params });
  }

  /** The goal cost account (AGT-5014 T5); 404 while the route does not exist. */
  costAccount(workspaceId: string, projectId: string, key: string) {
    return this.http.get<GoalCostAccount>(`/api/workspaces/${encodeURIComponent(workspaceId)}/projects/${encodeURIComponent(projectId)}/quota/goals/${encodeURIComponent(key)}`);
  }

  /** The members of the project team and the workspace team; Owner only. */
  team(project: string) {
    return this.http.post<GoalTeam>(`/api/projects/${encodeURIComponent(project)}/team/load`, null);
  }

  /** Writes the member that answers for the goal; Owner only. */
  set(project: string, key: string, fields: { owner: string; expectedRevision: string }) {
    return this.http.put<GoalWriteResult>(this.goalUrl(project, key), fields);
  }

  /** Pausing and resuming need the Owner role; the server refuses others with 403. */
  move(project: string, key: string, move: GoalMove) {
    return this.http.post<GoalWriteResult>(`${this.goalUrl(project, key)}/move`, move);
  }

  private goalUrl(project: string, key: string): string {
    return `/api/projects/${encodeURIComponent(project)}/goals/${encodeURIComponent(key)}`;
  }
}
