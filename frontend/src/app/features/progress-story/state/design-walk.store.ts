import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import type { Subscription } from 'rxjs';
import { readEachProject, sameProjects } from '../../../core/workspace/per-project-reads';
import { mergeWalkLists, type DesignWalk, type DesignWalkList } from '../models/design-walk';

/**
 * Design walks for Progress & Story (AGT-5057) from
 * `GET /api/projects/{project}/design-walks`. The view passes the projects of
 * the milestone digest: one project, or every project of the header
 * workspace. A walk reviews the whole Studio, so the projects of one
 * workspace answer the same walks; the store keeps each walk once.
 */
@Injectable({ providedIn: 'root' })
export class DesignWalkStore {
  private readonly http = inject(HttpClient);
  private projects: readonly string[] = [];
  private request: Subscription | null = null;
  private generation = 0;

  /** Walks newest first; null before the first answer. */
  readonly walks = signal<readonly DesignWalk[] | null>(null);
  readonly error = signal<string | null>(null);

  /** Read the walks of these projects; the same projects read nothing again unless forced. */
  load(projects: readonly string[], force = false): void {
    if (!force && sameProjects(projects, this.projects)) return;
    this.projects = [...projects];
    this.request?.unsubscribe();
    const generation = ++this.generation;
    this.walks.set(null);
    this.error.set(null);
    if (!projects.length) return;
    this.request = readEachProject(projects, project =>
      this.http.get<DesignWalkList>(`/api/projects/${encodeURIComponent(project)}/design-walks`)).subscribe(reads => {
      if (generation !== this.generation) return;
      const answered = reads.flatMap(read => read.value ? [read.value] : []);
      if (!answered.length) {
        this.error.set('The design walks could not be loaded.');
        return;
      }
      this.walks.set(mergeWalkLists(answered));
    });
  }
}
