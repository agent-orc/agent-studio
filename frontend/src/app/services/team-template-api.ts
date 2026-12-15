import { HttpClient } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { templatePath, type TemplateCatalog, type TemplateVersion } from '../models/team-template.model';

@Injectable({ providedIn: 'root' })
export class TeamTemplateApi {
  private readonly http = inject(HttpClient);

  list(workspaceId: string) {
    return this.http.post<TemplateCatalog>(templatePath(workspaceId) + '/list', null);
  }

  place(workspaceId: string, template: TemplateVersion, projectId: string | null, placementId: string) {
    return this.http.post<{ version: string }>(templatePath(workspaceId) + '/place', { template, projectId, placementId });
  }
}
