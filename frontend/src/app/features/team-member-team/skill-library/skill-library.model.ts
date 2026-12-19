/** One installed skill package; `error` carries the sidecar validator message (AGT-5076). */
export interface SkillLibraryEntry {
  package: string;
  id: string | null;
  kind: string | null;
  version: string | null;
  ownerRoleId: string | null;
  roles: string[];
  paths: string[];
  modes: string[];
  error: string | null;
}

/** A card whose runs recorded the skill in their version set. */
interface SkillUsageCard {
  projectId: string;
  projectName: string;
  cardKey: string;
  title: string | null;
  state: string | null;
  lastUsedUtc: string;
  runs: number;
  versions: string[];
}

export interface SkillLibraryDetail {
  skill: SkillLibraryEntry;
  usage: SkillUsageCard[];
}

export const skillLibraryPath = (workspaceId: string) => `/api/workspaces/${encodeURIComponent(workspaceId)}/skills`;

/** The detail route takes the two parts of `namespace/name` as separate segments. */
export function skillDetailPath(workspaceId: string, skillId: string): string {
  return skillLibraryPath(workspaceId) + '/' + skillId.split('/').map(encodeURIComponent).join('/');
}

const KIND_LABELS: Readonly<Record<string, string>> = {
  'area-best-practice': 'Area best practice',
  'task-procedure': 'Task procedure',
  'project-knowledge': 'Project knowledge',
  'role-knowledge': 'Role knowledge',
};

export function skillKindLabel(kind: string | null): string {
  return kind ? KIND_LABELS[kind] ?? kind : '';
}
