/**
 * Release pages (Owner decision E18, AGT-4788): wire types of
 * `GET /api/projects/{project}/deploy/release-pages[/{version}[/changelog]]`
 * and `GET /api/projects/{project}/deploy/changelog`.
 */
export interface ReleasePageRef {
  releaseId: string;
  version: string;
  commitSha: string;
  channel: string;
  createdAtUtc: string;
}

export interface ReleasePageEnvironment {
  environmentId: string;
  name: string;
  kind: string;
  /** When the release went live there; null when no run or report says it. */
  sinceUtc: string | null;
}

export interface ReleasePageCard {
  key: string;
  title: string;
  /** The release note: an edited note, else the card title. */
  note: string;
  maintenance: boolean;
  edited: boolean;
}

/** Cards of one plan (the card's primary Dossier); both paths are null for cards without a plan. */
export interface ReleasePagePlan {
  dossierPath: string | null;
  dossierId: string | null;
  title: string;
  cards: ReleasePageCard[];
}

export type ReleaseChangeLink = 'wiki' | 'steering' | 'prompts' | 'persona' | 'none';

export interface ReleaseChangedPath {
  group: 'document' | 'instruction' | 'persona';
  /** current-state, guide, reference, dossier, document; prompt, skill, agent-doc, rule, charter. */
  kind: string;
  path: string;
  status: 'added' | 'changed' | 'removed' | 'renamed';
  oldPath: string | null;
  link: ReleaseChangeLink;
  /** The docs-relative wiki path, or the persona id. */
  linkTarget: string | null;
}

export interface ReleasePersonaRevision {
  id: string;
  title: string | null;
  fromRevision: string | null;
  toRevision: string | null;
  status: 'added' | 'changed' | 'removed' | 'renamed';
}

export type ReleasePageChangeState = 'ready' | 'pending' | 'unavailable' | 'first-release';

export interface ReleasePageChanges {
  state: ReleasePageChangeState;
  reason: string | null;
  documents: ReleaseChangedPath[];
  instructions: ReleaseChangedPath[];
  personas: ReleasePersonaRevision[];
}

export interface ReleasePageView {
  release: ReleasePageRef;
  previous: ReleasePageRef | null;
  /** True until the release succeeded in Production, as for the release notes. */
  preview: boolean;
  liveIn: ReleasePageEnvironment[];
  plans: ReleasePagePlan[];
  changes: ReleasePageChanges;
}

export interface ReleasePageListItem {
  release: ReleasePageRef;
  cardCount: number;
  liveIn: ReleasePageEnvironment[];
}

export interface ReleaseChangelogResponse {
  releaseId: string;
  version: string;
  changesState: ReleasePageChangeState;
  reason: string | null;
  /** Null while the release commits are still being compared. */
  markdown: string | null;
}

export interface ProjectChangelogFile {
  path: string;
  content: string;
}

/**
 * The product state of a changed document or instruction (AGT-4785). The
 * release page leaves one slot per row for it; AGT-4788 does not compute it.
 */
export interface ReleaseProductState {
  label: string;
  tone: 'success' | 'warning' | 'danger' | 'info' | 'neutral' | 'running';
}

/** Views of the release route: the list, one release, its generated notes, and the project changelog. */
export type ReleasePagesView = 'list' | 'release' | 'notes' | 'changelog';
