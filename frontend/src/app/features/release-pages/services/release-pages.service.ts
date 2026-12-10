import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import type {
  ProjectChangelogFile,
  ReleaseChangelogResponse,
  ReleasePageListItem,
  ReleasePageView,
} from '../release-pages.model';

@Injectable({ providedIn: 'root' })
export class ReleasePagesService {
  private readonly http = inject(HttpClient);

  list(project: string) {
    return this.http.get<ReleasePageListItem[]>(`${this.root(project)}/release-pages`);
  }

  page(project: string, version: string) {
    return this.http.get<ReleasePageView>(`${this.root(project)}/release-pages/${encodeURIComponent(version)}`);
  }

  changelogSection(project: string, version: string) {
    return this.http.get<ReleaseChangelogResponse>(
      `${this.root(project)}/release-pages/${encodeURIComponent(version)}/changelog`);
  }

  changelogFile(project: string) {
    return this.http.get<ProjectChangelogFile>(`${this.root(project)}/changelog`);
  }

  private root(project: string): string {
    return `/api/projects/${encodeURIComponent(project)}/deploy`;
  }
}
