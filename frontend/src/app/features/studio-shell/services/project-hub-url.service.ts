import { Injectable, effect, inject, signal, untracked } from '@angular/core';
import {
  DEPLOY_STEPS_QUERY,
  isDeployStepsQuery,
  isProjectHubRoute,
  parseProjectHubRoute,
  projectHubRoute,
  type ProjectHubRouteProject,
  resolveProjectSection,
  withProjectHubRoute,
} from '../../project-detail/route';
import { WorkspaceManagerService } from '../../../core/workspace/workspace-manager.service';
import { TaskService } from '../../../services/task.service';
import { withRouteSegment } from '../../../core/navigation/url-hash.util';
import type { StudioTab, StudioTabReusePolicy, WikiTabTarget } from '../../../core/navigation/studio-tab';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';

/**
 * Owns the canonical Project Hub route in Studio mode. Keeping registry
 * resolution and browser-history coordination out of App prevents the root
 * component from becoming the system of record for another feature.
 */
@Injectable({ providedIn: 'root' })
export class ProjectHubUrlService {
  private readonly tabs = inject(StudioTabStateService);
  private readonly tasks = inject(TaskService);
  private readonly workspaceManager = inject(WorkspaceManagerService);

  private readonly projects = signal<readonly ProjectHubRouteProject[]>([]);
  private readonly registryLoaded = signal(false);
  private readonly started = signal(false);
  readonly appliedRevision = signal(0);
  private routeInitialized = false;
  private deferredTab: StudioTab | null = null;

  constructor() {
    effect(() => {
      const started = this.started();
      const loaded = this.registryLoaded();
      this.projects();
      const tab = this.tabs.activeTab();
      if (!started || !loaded) return;
      untracked(() => {
        if (!this.routeInitialized) {
          this.routeInitialized = true;
          if (this.applyHash(false)) return;
          // A cold task (or other Studio) URL takes precedence over the tab
          // restored from localStorage. The route owner will activate its tab.
          if (window.location.hash && !isProjectHubRoute(window.location.hash)) {
            this.deferredTab = tab;
            return;
          }
        }
        if (this.deferredTab === tab) return;
        this.deferredTab = null;
        this.publish(tab);
      });
    });

    effect(() => {
      const revision = this.workspaceManager.registryChanged();
      if (revision === 0 || !this.started()) return;
      untracked(() => this.loadRegistry());
    });
  }

  start(): void {
    this.started.set(true);
    this.loadRegistry();
  }

  stop(): void {
    this.started.set(false);
    this.routeInitialized = false;
    this.deferredTab = null;
  }

  projectIdForName(projectName: string): string | null {
    return this.projects().find(project => project.displayName === projectName)?.id ?? null;
  }

  /** Use browser history so toolbar/keyboard traversal and the stable route remain one operation. */
  navigateDocumentHistory(delta: -1 | 1): void {
    const allowed = delta < 0
      ? this.tabs.canNavigateDocumentBack()
      : this.tabs.canNavigateDocumentForward();
    if (!allowed) return;
    history.go(delta);
  }

  /** Open one exact repository document in the project's in-app Wiki reader. */
  openWikiPage(projectName: string, relPath: string, reuse: StudioTabReusePolicy): boolean {
    const project = this.projects().find(candidate => candidate.displayName === projectName);
    const page = relPath.trim().replace(/^docs\//i, '');
    if (!project || !page) return false;
    this.tabs.open({
      kind: 'hub',
      projectName: project.displayName,
      section: 'wiki',
      wikiTarget: { kind: 'page', relPath: page },
    }, reuse);
    return true;
  }

  /** Resolve the current hash into the Studio's in-editor Project Hub tab. */
  applyHash(closeWhenMissing: boolean): boolean {
    if (!this.registryLoaded()) return false;
    const target = parseProjectHubRoute(window.location.hash, this.projects());
    if (!target) {
      if (closeWhenMissing && this.tabs.activeTab()?.kind === 'hub') {
        this.tabs.activateAllProjectsBoard();
      }
      return false;
    }

    if (target.legacySlug || target.legacySection) {
      const canonicalRoute = target.section === 'workbenches'
        ? projectDossierRoute(target.project.id, target.workbenchId, target.objectFocus) + target.query
        : projectHubRoute(target.project.id, target.section) + target.query;
      this.writeHash(withRouteSegment(window.location.hash, canonicalRoute), 'replace');
    }

    const openRouteTab = (tab: StudioTab): void => {
      if (closeWhenMissing) this.tabs.restoreDocumentRoute(tab);
      else this.tabs.open(tab, 'new');
    };
    if (target.workbenchId) {
      openRouteTab({
        kind: 'workbench', projectName: target.project.displayName,
        projectId: target.project.id, workbenchId: target.workbenchId, objectFocus: target.objectFocus,
      });
    } else if (target.section === 'workbenches') {
      this.tabs.open({ kind: 'workbenches', projectName: target.project.displayName });
    } else {
      // The hub tab keeps Deploy's Run steps view as its `pipeline` section.
      const runSteps = target.section === 'deploy' && isDeployStepsQuery(target.query);
      openRouteTab({
        kind: 'hub',
        projectName: target.project.displayName,
        section: runSteps ? 'pipeline' : target.section,
        ...(target.section === 'wiki' ? { wikiTarget: wikiTargetFromQuery(target.query) } : {}),
        ...(target.section.startsWith('settings/') && new URLSearchParams(target.query).get('field') ? { settingKey: new URLSearchParams(target.query).get('field')! } : {}),
      });
    }
    this.appliedRevision.update(revision => revision + 1);
    return true;
  }

  private loadRegistry(): void {
    this.tasks.getRegistryWorkspaces({ includeArchived: false }).subscribe({
      next: workspaces => {
        this.projects.set((workspaces ?? []).flatMap(workspace => workspace.projects)
          .map(project => ({ id: project.id, displayName: project.displayName })));
        this.registryLoaded.set(true);
      },
      error: () => {
        // Preserve the URL. A later registry refresh can resolve it safely.
      },
    });
  }

  private publish(tab: StudioTab | null): void {
    // The graph owns its focus query and pushes its destination in the app route mirror.
    if (tab?.kind === 'graph') return;
    const current = parseProjectHubRoute(window.location.hash, this.projects());
    if (tab?.kind === 'hub') {
      const project = this.projects().find(candidate => candidate.displayName === tab.projectName);
      if (!project) return;
      const { rail: section, deployView } = resolveProjectSection(tab.section);
      const sameDestination = current?.project.id === project.id && current.section === section;
      const currentQuery = sameDestination ? current.query : '';
      const query = section === 'wiki'
        ? wikiTargetQuery(tab.wikiTarget)
        : section === 'deploy' && deployView === 'steps' ? DEPLOY_STEPS_QUERY
        : section === 'deploy' && isDeployStepsQuery(currentQuery) ? ''
        : section.startsWith('settings/') ? (tab.settingKey ? '?field=' + encodeURIComponent(tab.settingKey) : '') : currentQuery;
      const sameTarget = sameDestination && current?.query === query;
      const next = withProjectHubRoute(window.location.hash, project.id, section, query);
      this.writeHash(next, sameTarget && current?.legacySlug ? 'replace' : 'push');
      return;
    }

    if (tab?.kind === 'workbench') {
      const project = this.projects().find(candidate => candidate.displayName === tab.projectName);
      if (!project) return;
      const route = projectDossierRoute(project.id, tab.workbenchId, tab.objectFocus);
      this.writeHash(withRouteSegment(window.location.hash, route), 'push');
      return;
    }

    if (tab?.kind === 'workbenches' && tab.projectName) {
      const project = this.projects().find(candidate => candidate.displayName === tab.projectName);
      if (!project) return;
      const sameOverview = current?.project.id === project.id && current.section === 'workbenches' && !current.workbenchId;
      const route = projectDossierRoute(project.id, null) + (sameOverview ? current.query : '');
      this.writeHash(withRouteSegment(window.location.hash, route), sameOverview ? 'replace' : 'push');
      return;
    }

    // Unknown future `/projects/...` shapes stay untouched for their owner.
    if (current && isProjectHubRoute(window.location.hash)) {
      this.writeHash(withRouteSegment(window.location.hash, null), 'push');
    }
  }

  private writeHash(hash: string, mode: 'push' | 'replace'): void {
    if (window.location.hash === hash) return;
    try {
      history[mode === 'push' ? 'pushState' : 'replaceState'](
        null,
        '',
        window.location.pathname + window.location.search + hash,
      );
    } catch {
      /* Browser history may be unavailable in embedded/test environments. */
    }
  }
}

function projectDossierRoute(projectId: string, workbenchId: string | null, objectFocus?: string): string {
  const base = `/projects/${encodeURIComponent(projectId.trim().toUpperCase())}/workbenches`;
  return workbenchId ? `${base}/${encodeURIComponent(workbenchId)}${objectFocus ? `/items/${encodeURIComponent(objectFocus)}` : ''}` : base;
}

function wikiTargetFromQuery(query: string): WikiTabTarget {
  const params = new URLSearchParams(query.startsWith('?') ? query.slice(1) : query);
  const page = params.get('page')?.trim();
  if (page) return { kind: 'page', relPath: page };
  const folder = params.get('folder')?.trim();
  if (folder) return { kind: 'folder', relPath: folder };
  return { kind: 'overview' };
}

function wikiTargetQuery(target: WikiTabTarget | undefined): string {
  if (!target || target.kind === 'overview') return '';
  return `?${target.kind}=${encodeURIComponent(target.relPath)}`;
}
