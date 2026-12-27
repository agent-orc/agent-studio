import { Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { TaskState, type GroupedJobs, type RegistryProjectSummary, type RegistryWorkspaceListItem, type TaskInfo } from '../models/task.model';
import { combineReads, settledBy } from '../utils/first-load';
import { ProjectLookupService } from './project-lookup.service';
import { TaskService } from './task.service';

const STORAGE_KEY = 'studio.workspaceScope';
const ALL_WORKSPACES = '';

/**
 * The workspace chosen in the header (AGT-5115). Overview, Taskboard,
 * Projects, Decisions and the Run pages read their cards and projects through
 * this scope; `''` is All workspaces.
 *
 * The choice is kept per browser. Without one, the default is the workspace
 * the user works in: the one with the most running cards, then the most open
 * cards, then the registry default. The default is fixed once the board feed
 * arrived, so it does not move while cards change lanes.
 */
@Injectable({ providedIn: 'root' })
export class WorkspaceScopeService {
  private readonly lookup = inject(ProjectLookupService);
  private readonly tasks = inject(TaskService);
  private readonly chosen = signal<string | null>(readStoredWorkspaceScope());
  private readonly settledDefault = signal<string | null>(null);

  readonly workspaceId = computed<string>(() => {
    const workspaces = this.lookup.workspaceList();
    const chosen = this.chosen();
    if (chosen === ALL_WORKSPACES) return ALL_WORKSPACES;
    if (chosen && workspaces.some(workspace => workspace.id === chosen)) return chosen;
    const settled = this.settledDefault();
    if (settled && workspaces.some(workspace => workspace.id === settled)) return settled;
    return workedInWorkspace(workspaces, this.tasks.grouped());
  });
  readonly workspace = computed<RegistryWorkspaceListItem | null>(() =>
    this.lookup.workspaceList().find(workspace => workspace.id === this.workspaceId()) ?? null);
  /**
   * The chosen workspace when it limits anything: null for All workspaces and
   * for a workspace that holds every active project, so a single-workspace
   * installation keeps the unfiltered, server-paged board.
   */
  private readonly limitingWorkspace = computed<RegistryWorkspaceListItem | null>(() => {
    const workspace = this.workspace();
    if (!workspace) return null;
    const others = this.lookup.workspaceList().filter(entry => entry.id !== workspace.id);
    return others.some(entry => entry.projects.some(project => !project.archived)) ? workspace : null;
  });
  /** Project names and lower-case ids of the chosen workspace; null when every project is in scope. */
  private readonly projectKeys = computed<ReadonlySet<string> | null>(() => {
    const workspace = this.limitingWorkspace();
    if (!workspace) return null;
    return new Set(workspace.projects.filter(project => !project.archived)
      .flatMap(project => [project.displayName, project.id.toLowerCase()]));
  });
  /** Project names of the chosen workspace; null when every project is in scope. */
  readonly projectNames = computed<ReadonlySet<string> | null>(() => {
    const workspace = this.limitingWorkspace();
    return workspace ? new Set(workspace.projects.filter(project => !project.archived).map(project => project.displayName)) : null;
  });
  /**
   * Active projects of the chosen workspace, of every workspace for All
   * workspaces, in registry order. The workspace-wide Goals, Insights, Wiki
   * and Progress & Story views read these projects (AGT-5116).
   */
  readonly projects = computed<readonly RegistryProjectSummary[]>(() => {
    const id = this.workspaceId();
    return this.lookup.workspaceList()
      .filter(workspace => !id || workspace.id === id)
      .flatMap(workspace => workspace.projects.filter(project => !project.archived));
  });
  /**
   * Whether `grouped` and `jobs` come from an answer (AGT-5403). They wait for
   * the registry too, so a count does not change when the scope arrives.
   */
  readonly boardRead = settledBy(this.tasks.boardRead, this.lookup.registryRead);
  readonly projectsRead = this.lookup.registryRead;
  /** The same for a figure of cards per registry project. */
  readonly projectBoardRead = combineReads(this.boardRead, this.projectsRead);
  /** The board feed limited to the cards of the chosen workspace. */
  readonly grouped = computed<GroupedJobs>(() => scopeGrouped(this.tasks.grouped(), this.projectNames()));
  readonly jobs = computed<TaskInfo[]>(() => {
    const names = this.projectNames();
    return names ? this.tasks.jobs().filter(task => names.has(task.projectName)) : this.tasks.jobs();
  });

  constructor() {
    effect(() => {
      if (this.chosen() !== null || this.settledDefault() !== null) return;
      if (!this.lookup.loaded() || !this.tasks.jobs().length) return;
      const id = untracked(() => workedInWorkspace(this.lookup.workspaceList(), this.tasks.grouped()));
      if (id) this.settledDefault.set(id);
    });
  }

  select(workspaceId: string): void {
    this.chosen.set(workspaceId);
    try { localStorage.setItem(STORAGE_KEY, workspaceId); } catch { /* storage blocked */ }
  }

  /** True when a project, by name or registry id, belongs to the chosen workspace. Facts without a project stay in scope. */
  includes(project: string | null | undefined): boolean {
    const keys = this.projectKeys();
    if (!keys || !project) return true;
    return keys.has(project) || keys.has(project.toLowerCase());
  }
}

/** The workspace chosen on this device: `''` for All workspaces, null without a choice. */
export function readStoredWorkspaceScope(): string | null {
  try { return localStorage.getItem(STORAGE_KEY); } catch { return null; }
}

/** Every lane of the feed limited to the named projects; the feed itself when `names` is null. */
export function scopeGrouped(grouped: GroupedJobs, names: ReadonlySet<string> | null): GroupedJobs {
  if (!names) return grouped;
  const scoped = {} as GroupedJobs;
  for (const lane of Object.keys(grouped) as (keyof GroupedJobs)[]) {
    const tasks = grouped[lane];
    scoped[lane] = Array.isArray(tasks) ? tasks.filter(task => names.has(task.projectName)) : tasks;
  }
  return scoped;
}

/** The workspace with the most running cards, then the most open cards, then the registry default. */
export function workedInWorkspace(workspaces: readonly RegistryWorkspaceListItem[], grouped: GroupedJobs): string {
  const registryDefault = workspaces.find(workspace => workspace.isDefault) ?? workspaces[0];
  const running = new Set<string>([TaskState.Progress, TaskState.AutoReview]);
  const closed = new Set<keyof GroupedJobs>(['completed', 'archive', 'review']);
  const runningBy = new Map<string, number>();
  const openBy = new Map<string, number>();
  for (const lane of Object.keys(grouped) as (keyof GroupedJobs)[]) {
    if (closed.has(lane)) continue;
    for (const task of grouped[lane] ?? []) {
      openBy.set(task.projectName, (openBy.get(task.projectName) ?? 0) + 1);
      if (running.has(task.state)) runningBy.set(task.projectName, (runningBy.get(task.projectName) ?? 0) + 1);
    }
  }
  const score = (workspace: RegistryWorkspaceListItem, counts: Map<string, number>) =>
    workspace.projects.reduce((total, project) => total + (counts.get(project.displayName) ?? 0), 0);
  let best: { id: string; running: number; open: number } | null = null;
  // The registry default goes first, so it wins a tie.
  for (const workspace of [registryDefault, ...workspaces.filter(entry => entry !== registryDefault)]) {
    if (!workspace) continue;
    const candidate = { id: workspace.id, running: score(workspace, runningBy), open: score(workspace, openBy) };
    if (!best || candidate.running > best.running || (candidate.running === best.running && candidate.open > best.open)) best = candidate;
  }
  return best?.id ?? ALL_WORKSPACES;
}
