import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import type { GoalList } from '../models/project-goals.model';

@Injectable({ providedIn: 'root' })
export class ProjectGoalsService {
  private readonly http = inject(HttpClient);

  list(project: string) {
    return this.http.get<GoalList>(`/api/projects/${encodeURIComponent(project)}/goals`);
  }
}
