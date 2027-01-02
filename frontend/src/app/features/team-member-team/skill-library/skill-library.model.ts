import { taskPanePath } from '../../../core/navigation/task-detail-pane';
import { withRouteSegment } from '../../../core/navigation/url-hash.util';

/** One installed skill package; `error` carries the sidecar validator message (AGT-5076). */
export interface SkillLibraryEntry {
  package: string;
  id: string | null;
  kind: string | null;
  version: string | null;
  status?: 'candidate' | 'released' | 'paused' | null;
  ownerRoleId: string | null;
  roles: string[];
  paths: string[];
  modes: string[];
  error: string | null;
  /** `product` for packages of the installation, `workspace` for packages stored for this workspace (AGT-5259). */
  scope: 'product' | 'workspace';
  /** The product skill id a workspace package is delivered instead of, or null. */
  replaces: string | null;
}

/** Older servers omit status. A future status gets a neutral indicator until the client recognizes it. */
export function skillReleaseLabel(status: SkillLibraryEntry['status']) {
  switch (status) {
    case 'candidate': return { label: 'Candidate', tone: 'info' } as const;
    case 'released': return { label: 'Released', tone: 'success' } as const;
    case 'paused': return { label: 'Paused', tone: 'warning' } as const;
    case null:
    case undefined: return null;
    default: return { label: 'Unknown', tone: 'neutral' } as const;
  }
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

/** A review finding that names the skill, on the card it was raised for (AGT-5267). */
interface SkillFindingView {
  projectId: string;
  projectName: string;
  cardKey: string;
  aspect: string;
  section: string | null;
  subject: string;
  contract: string;
  violation: string;
  evidence: string;
  atUtc: string;
}

/** The findings raised against one skill version, newest first. */
export interface SkillVersionFindings {
  version: string | null;
  digests: string[];
  findings: SkillFindingView[];
}

export interface SkillLibraryDetail {
  skill: SkillLibraryEntry;
  usage: SkillUsageCard[];
  pins: SkillLibraryPin[];
  findings: SkillVersionFindings[];
}

/** A project the revision card can be created in, with its findings on the version. */
interface SkillRevisionProject {
  id: string;
  name: string;
  findings: number;
}

/** Preview of a revision card for the owner role; the card itself is created through `POST /api/tasks`. */
export interface SkillRevisionProposal {
  skillId: string;
  version: string | null;
  ownerRoleId: string;
  title: string;
  summary: string;
  promptMarkdown: string;
  findings: number;
  projects: SkillRevisionProject[];
}

export const skillLibraryPath = (workspaceId: string) => `/api/workspaces/${encodeURIComponent(workspaceId)}/skills`;

/** The detail route takes the two parts of `namespace/name` as separate segments. */
export function skillDetailPath(workspaceId: string, skillId: string): string {
  return skillLibraryPath(workspaceId) + '/' + skillId.split('/').map(encodeURIComponent).join('/');
}

/** The revision card preview of one version's findings. */
export function skillRevisionProposalPath(workspaceId: string, skillId: string, version: string | null): string {
  const query = version === null ? '' : '?version=' + encodeURIComponent(version);
  return skillDetailPath(workspaceId, skillId) + '/revision-proposal' + query;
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
