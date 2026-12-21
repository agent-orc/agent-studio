import { taskPanePath } from '../../../core/navigation/task-detail-pane';
import { withRouteSegment } from '../../../core/navigation/url-hash.util';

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
export interface SkillUsageCard {
  projectId: string;
  projectName: string;
  cardKey: string;
  title: string | null;
  state: string | null;
  lastUsedUtc: string;
  runs: number;
  versions: string[];
}

/** A project pin of the skill (AGT-5258): runs of that project deliver the retained text of `digest`. */
interface SkillLibraryPin {
  projectId: string;
  projectName: string;
  version: string;
  digest: string;
  setBy: string;
  setAtUtc: string;
}

export interface SkillLibraryDetail {
  skill: SkillLibraryEntry;
  usage: SkillUsageCard[];
  pins: SkillLibraryPin[];
}

export const skillLibraryPath = (workspaceId: string) => `/api/workspaces/${encodeURIComponent(workspaceId)}/skills`;

/** The detail route takes the two parts of `namespace/name` as separate segments. */
export function skillDetailPath(workspaceId: string, skillId: string): string {
  return skillLibraryPath(workspaceId) + '/' + skillId.split('/').map(encodeURIComponent).join('/');
}

/**
 * The card a usage row names, as a Studio task route (AGT-5262). A card that no longer
 * exists keeps only its job id and a null title, so it has no card to open.
 */
export function skillUsageCardHref(card: Pick<SkillUsageCard, 'cardKey' | 'title'>, currentHash = ''): string | null {
  return card.title === null ? null : withRouteSegment(currentHash, taskPanePath(card.cardKey, null));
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
