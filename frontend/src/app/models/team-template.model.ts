export interface TemplateVersion {
  id: string;
  version: number;
}

interface TemplatePlace {
  projectId: string | null;
  name: string;
  version: string | null;
}

export interface TeamFigureValue {
  figure: string;
  value: number | null;
  basis: number;
}

export interface TemplateEntry {
  template: TemplateVersion;
  name: string;
  shipped?: boolean;
  purpose?: string | null;
  roles: string[];
  runs: TemplatePlace[];
  /** Figures of the current versions of the teams placed from this template version (AGT-4965). */
  figures?: TeamFigureValue[];
}

export interface TemplateCatalog {
  templates: TemplateEntry[];
  places: TemplatePlace[];
}

export interface TemplateChange {
  category: 'Member' | 'Relation' | 'Right';
  change: 'Added' | 'Removed' | 'Changed';
  subject: string;
  before: string | null;
  after: string | null;
}

export function templatePath(workspaceId: string): string {
  return `/api/workspaces/${encodeURIComponent(workspaceId)}/team-templates`;
}

export function versionKey(entry: TemplateEntry): string {
  return `${entry.template.id}:${entry.template.version}`;
}

export function templateLabel(entry: TemplateEntry): string {
  return `${entry.name} · v${entry.template.version}`;
}
