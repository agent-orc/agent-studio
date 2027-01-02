import type { GraphOptions } from './graph-route-options';

/**
 * Studio view taxonomy. Navigation owns it since frontend layering F02 so
 * routing and persisted view state work without mounting the shell.
 *
 * The Increment 3 shell (AGT-5019) shows one view at a time beside the
 * sidebar. Each view ("tab" for historical reasons) has a `kind`; the state
 * service keeps recently opened views so closing one returns to the previous
 * view. Each view type carries the minimum
 * identifiers it needs; the renderer maps the kind to an existing feature
 * component (board, job-detail, etc.).
 */

/** Board tab - one per project; key `board:<projectName>` or `board:__all__`. */
export interface BoardTab { kind: 'board'; projectName: string; }

/** Workspace-wide orchestrator Feed; singleton key `feed`. */
interface FeedTab { kind: 'feed'; }
/** Increment 3 Decisions area (AGT-5020): a tab per hash route `#/decisions[/log|/changes|/activity]`. */
export const DECISIONS_VIEWS = ['needs', 'log', 'changes', 'activity'] as const;
export type DecisionsView = typeof DECISIONS_VIEWS[number];
/** Decisions view. Old desk URLs and saved tabs may omit the view. */
interface DecisionDeskTab { kind: 'decision-desk'; view?: DecisionsView }
export interface DecisionRecordTab { kind: 'decision-record'; id: string; }

export interface IssueLocation { workspaceId: string; issueId: string }

export interface MagazineLocation {
  scope: string;
  slug?: string;
  revision?: number;
  /** Return to the Project Hub's Magazine list for an article opened there. */
  fromProjectHub?: true;
  fromIssue?: IssueLocation;
}

/** One editor tab per scope, showing its list or an article. */
export interface MagazineTab extends MagazineLocation { kind: 'magazine'; label?: string }

/**
 * Which project scope a task tab was opened in (AGT-2692).
 *
 * Stamped from the tab that was active at open time, never from the task's
 * own project. The detail view always loads its data through the owning
 * project's handle; this type only answers "which project is the app scoped
 * to while this tab is active", so a task opened from the cross-project board
 * keeps the shell in "All projects".
 */
export type TaskTabScope =
  | { kind: 'all-projects' }
  | { kind: 'project'; projectName: string };

/** Task-detail tab — one per opened job; key `task:<taskKey>`. */
export interface TaskTab { kind: 'task'; taskKey: string; scope?: TaskTabScope; }

/**
 * Stable target inside a project's Wiki. The document or folder path belongs
 * to the shell-tab identity. Viewer modes such as Doc, Report, Source, and Edit
 * remain local substate of that tab.
 */
export type WikiTabTarget =
  | { kind: 'overview' }
  | { kind: 'page'; relPath: string; title?: string }
  | { kind: 'folder'; relPath: string; title?: string };

/** Caller-owned intent for opening an editor target. */
export type StudioTabReusePolicy = 'replace-current' | 'new';

/** One address in the Wiki/Dossier document-family navigation stack. */
export type DocumentTabTarget =
  | { kind: 'wiki'; projectName: string; wikiTarget: WikiTabTarget }
  | {
      kind: 'workbench';
      projectName: string;
      projectId?: string;
      workbenchId: string;
      objectFocus?: string;
      title?: string;
      key?: string;
    };

/** Persisted, bounded browser-like history owned by one document tab. */
export interface DocumentTabHistory {
  entries: DocumentTabTarget[];
  index: number;
}

/**
 * Deck tab. Project rails share `hub:<projectName>` and adopt a newly requested
 * section in place. Wiki targets are first-class internal destinations, keyed
 * by project plus exact page or folder path.
 */
interface HubTab {
  kind: 'hub';
  projectName: string;
  section?: string;
  wikiTarget?: WikiTabTarget;
  /** Optional exact row target when a task post-step links into Project Pipeline. */
  pipelineStepId?: string;
  /** AGT-3580: the `data-setting-key` field a remedy link focuses on the Settings rail. */
  settingKey?: string;
  /** Present only while this tab belongs to the Wiki/Dossier family. */
  documentHistory?: DocumentTabHistory;
  /** Stable identity of an explicitly reusable Wiki/Dossier editor tab. */
  documentId?: string;
}

/** Shared overview, workspace-wide or filtered to one project. */
interface GraphTab { kind: 'graph'; projectName: string | null; options: GraphOptions; }

interface WorkbenchesTab { kind: 'workbenches'; projectName: string | null; }

/** Isolated read-only Dossier viewer, one tab per project + Dossier id. */
interface WorkbenchTab {
  kind: 'workbench';
  projectName: string;
  /** Immutable registry id used by the canonical Project Hub URL. */
  projectId?: string;
  workbenchId: string;
  objectFocus?: string;
  title?: string;
  /** Stable short reference shown by compact context surfaces when available. */
  key?: string;
  documentHistory?: DocumentTabHistory;
  documentId?: string;
}

export interface WikiTabNavigationRequest {
  target: WikiTabTarget;
  reuse: StudioTabReusePolicy;
}

/** Full-screen diff tab; key `diff:<commitSha>`. */
interface DiffTab { kind: 'diff'; commitSha: string; }

/** Full-screen activity tab; key `activity:<taskKey>`. */
interface ActivityTab { kind: 'activity'; taskKey: string; }

/**
 * Embedded Project-URL preview tab (AGT-2067) — one per configured URL;
 * key `url-preview:<projectName>:<urlId>`. Renders the URL inside a
 * sandboxed iframe (split-view beside the Orchestrator side sheet) instead
 * of jumping to an external browser tab.
 */
interface UrlPreviewTab { kind: 'url-preview'; projectName: string; urlId: string; }

/** Workspace settings tab — global settings surface opened from the ActivityBar gear. */
interface WorkspaceSettingsTab { kind: 'workspace-settings'; }

/** Workspace deployment matrix, independent of the selected project. */
interface DeploymentDashboardTab { kind: 'deployment-dashboard'; }
interface StructureTab { kind: 'structure'; projectName?: string; }
export interface TeamTab {
  kind: 'team';
  teamMemberId: string | null;
  /** The tab of the Team page itself (`?tab=people`); absent means Work. */
  tab?: 'people' | 'manage';
  workspaceId?: string;
  issueId?: string;
  goalKey?: string;
  reportId?: string;
  memberSection?: 'notes';
  /** AGT-5262: the skill the Skill library opens on (`?skill=` on `/workspace/team/skills`). */
  skillId?: string;
}

/**
 * The page of one goal (AGT-5288, owner decision E8): `#/goals/<project>/<goalKey>`.
 * `projectName` is what the address names (registry id, display name or short
 * code); the goal API resolves each of them.
 */
export interface GoalTab { kind: 'goal'; projectName: string; goalKey: string; }

/**
 * Workspace pages that need no project (AGT-5019): the project directory
 * (every workspace with its projects and their destinations) and the
 * orchestrator chat sessions, whose rows open in the orchestrator side sheet.
 */
/** `insights` and `wiki` are the workspace-wide Insights and Wiki, opened with All projects (AGT-5116). */
/** `benchmark` is the Benchmark board of all benchmark runs (AGT-5182). */
/** `workspaces` is the overview of every workspace, whatever the header scope (AGT-5561). */
export type WorkspacePage = 'projects' | 'workspaces' | 'chats' | 'chat' | 'style-system' | 'insights' | 'wiki' | 'benchmark';

/**
 * Progress & Story (AGT-5026): the milestone digest of one project, a page of
 * the Work group like the project directory. One view (key
 * `welcome:progress`) whose project follows the header picker; without a
 * project it shows the scoped project, else the first one.
 */
interface ProgressPageTab { kind: 'welcome'; page: 'progress'; projectName?: string; }

/** The journal (AGT-5599): one view (key `welcome:journal`) whose project follows the header picker; without one it covers the header workspace. */
interface JournalPageTab { kind: 'welcome'; page: 'journal'; projectName?: string; }

/**
 * Increment 3 Run pages (AGT-5023): Development, Delivery and Operations
 * across the installation. One view per area (key `welcome:<area>`) whose
 * `view` is the page tab, each with its own hash route `#/<area>[/<view>]`.
 */
export const RUN_AREA_VIEWS = {
  development: ['overview', 'completed', 'hosts', 'usage', 'security'],
  delivery: ['environments', 'flow', 'history', 'runbooks', 'studio-version'],
  operations: ['overview', 'infrastructure', 'monitoring', 'security', 'incidents', 'recovery', 'distribution', 'backups'],
} as const;
export type RunArea = keyof typeof RUN_AREA_VIEWS;
export type RunAreaView<A extends RunArea = RunArea> = typeof RUN_AREA_VIEWS[A][number];
export type RunPageTab = { [A in RunArea]: { kind: 'welcome'; page: A; view: RunAreaView<A> } }[RunArea];

export function isRunArea(value: string | undefined): value is RunArea {
  return value !== undefined && Object.hasOwn(RUN_AREA_VIEWS, value);
}

export function isRunAreaView<A extends RunArea>(area: A, value: string): value is RunAreaView<A> {
  return (RUN_AREA_VIEWS[area] as readonly string[]).includes(value);
}

/** Workspace overview (welcome), or one of the workspace pages. */
type WelcomeTab = { kind: 'welcome'; page?: WorkspacePage } | ProgressPageTab | JournalPageTab | RunPageTab;

export type StudioTab = BoardTab | FeedTab | DecisionDeskTab | DecisionRecordTab | MagazineTab | TaskTab | HubTab | WorkbenchesTab | GraphTab | WorkbenchTab | DiffTab | ActivityTab | UrlPreviewTab | WorkspaceSettingsTab | DeploymentDashboardTab | StructureTab | TeamTab | GoalTab | WelcomeTab;

/**
 * Build the stable target identity for a tab. Replaceable substate is omitted:
 * task pane tabs, Deck rails, and pipeline-row focus all
 * update the existing destination instead of creating duplicate shell tabs.
 */
export function studioTabKey(tab: StudioTab): string {
  switch (tab.kind) {
    case 'board':    return `board:${tab.projectName}`;
    case 'feed':     return 'feed';
    case 'decision-desk': return 'decision-desk';
    case 'decision-record': return `decision-record:${tab.id}`;
    case 'magazine': return `magazine:${tab.scope}`;
    case 'task':     return `task:${tab.taskKey}`;
    case 'hub': {
      if (tab.documentId) return `document:${tab.documentId}`;
      if (tab.section !== 'wiki') return `hub:${tab.projectName}`;
      const target = tab.wikiTarget;
      if (!target || target.kind === 'overview') return `hub:${tab.projectName}:wiki`;
      const path = target.relPath.trim().replace(/^docs\//i, '');
      return `hub:${tab.projectName}:wiki:${target.kind}:${encodeURIComponent(path)}`;
    }
    case 'graph': return 'graph';
    case 'workbenches': return `workbenches:${tab.projectName ?? '__all__'}`;
    case 'workbench': return tab.documentId
      ? `document:${tab.documentId}`
      : `workbench:${tab.projectName}:${tab.workbenchId}`;
    case 'diff':     return `diff:${tab.commitSha}`;
    case 'activity': return `activity:${tab.taskKey}`;
    case 'url-preview': return `url-preview:${tab.projectName}:${tab.urlId}`;
    case 'workspace-settings': return 'workspace-settings';
    case 'deployment-dashboard': return 'deployment-dashboard';
    case 'structure': return `structure:${tab.projectName ?? 'workspace'}`;
    case 'team': return `team:${tab.teamMemberId ?? 'all'}`;
    case 'goal': return `goal:${tab.projectName}:${tab.goalKey}`;
    case 'welcome':  return tab.page ? `welcome:${tab.page}` : 'welcome';
  }
}
