import { TaskReadingService } from '../../core/navigation/task-reading.service';
import { takeUntilDestroyed, toSignal } from '@angular/core/rxjs-interop';
import { BreakpointObserver } from '@angular/cdk/layout';
import { FocusGraphComponent } from '../focus-graph';
import { UpdateVersionBadgeComponent } from '../update';
import { SUB_APP_MENU } from '../../core/navigation/sub-app-menu.port';
import { DossierCatalogueService } from '../../services/dossier-catalogue.service';
import { UpdateClientService } from '../../services/update.service';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  ElementRef,
  HostListener,
  Injector,
  ViewEncapsulation,
  afterNextRender,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  type TemplateRef,
  Type,
  untracked,
  viewChild,
} from '@angular/core';
import { NgComponentOutlet, NgTemplateOutlet } from '@angular/common';
import { StudioHeaderCockpit } from './studio-shell.header-cockpit';
import type { TaskInfo, RegistryWorkspaceListItem, RegistryProjectSummary, WatchPathEntry, RegistryProjectUrl } from '../../models/task.model';
import { forkJoin, map, type Subscription } from 'rxjs';
import { TaskService } from '../../services/task.service';
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import { laneName } from '../../models/lane-presentation';
import { TaskState } from '../../models/task.model';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { PaneTabsComponent, type PaneTabDef } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import { StudioWelcomeComponent } from './components/studio-welcome/studio-welcome.component';
import { ClientService } from '../../services/client.service';
import { AuthSessionState, PRODUCT_NO_PROJECT_MESSAGE } from '../../services/auth.service';
import { FeatureFlagsService } from '../../services/feature-flags.service';
import { projectIdentity } from '../../services/project-identity.util';
import { TaskSelectionService } from '../task-detail/runtime';
import {
  PROJECT_RAIL_ITEMS,
  DEFAULT_PROJECT_RAIL_KEY,
  resolveProjectSection,
  type ProjectRailItem,
} from '../project-detail/components/project-shell/project-shell.config';
import { BoardFiltersService, flattenGrouped } from '../board';
import { UiPreferencesService } from '../../core/workspace/ui-preferences.service';
import { WorkspaceManagerService } from '../../core/workspace/workspace-manager.service';
import { WorkspaceOverlaysService } from '../../core/workspace/workspace-overlays.service';
import { ProjectLookupService } from '../../services/project-lookup.service';
import { WorkspaceScopeService } from '../../services/workspace-scope.service';
import { sameProjects } from '../../core/workspace/per-project-reads';
import { ThemeService } from './services/theme.service';
import type { ThemePreference } from './services/theme-token-sets';
import { projectRunnerMode, type ProjectPickupMode } from './studio-shell.auto-pickup';
import { MenuComponent, MenuItem, MenuItemClickEvent } from '@studio/ui/components/menu/index';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { WORKSPACES_OVERVIEW_ID, buildProjectPickerItems, buildWorkspacePickerItems, projectPickerLabel } from './studio-shell.menu-builders';
import { StudioTabStateService } from '../../core/navigation/studio-tab-state.service';
import { ProjectHubUrlService } from './services/project-hub-url.service';
import { StudioNavIconComponent } from './components/studio-nav-icon/studio-nav-icon';
import { OfflineBannerComponent } from '../../components/offline-banner/offline-banner.component';
import { StudioPanelStateService } from '../../core/navigation/studio-panel-state.service';
import type { ProjectSidebarRow } from './studio-shell.project-rows';
import { activeRegistryWorkspaces, archivedTabProject, visibleProjectRows } from './studio-shell.archive-state';
import type { MagazineTab, RunPageTab, StudioTab } from '../../core/navigation/studio-tab';
import { studioProjectSlug } from '../../core/navigation/studio-project-slug.util';
import { teamTabLabel } from './studio-shell.tab-labels';
import { taskIdFromKey, titleFromDocumentPath, truncateTabTitle } from './studio-shell.tab-labels';
import { requestErrorMessage } from './studio-shell.request-error';
import { ALL_PROJECTS_BOARD_NAME, taskTabProjectScope } from '../../core/navigation/task-tab-scope';
import { GlobalSearchComponent } from './components/global-search/global-search.component';
import { StudioKeyboardEntryComponent } from './components/studio-keyboard-entry/studio-keyboard-entry.component';
import { OrchestratorFeedStore } from '../orchestrator';
import { ChatSessionsPanelComponent, ChatViewComponent } from '../orchestrator/lazy';
import { OperatorAttentionService, R3CountsService } from '../operator-attention';
import { DecisionRecordViewComponent } from '../decision-records/decision-record-view/decision-record-view.component';
import { GoalPageComponent } from '../goals/lazy';
import { DecisionsAreaComponent } from '../operator-attention/lazy';
import { WorkOverviewComponent, WorkProjectsComponent, WorkWorkspacesComponent } from '../work-area';
import { RunAreaComponent } from '../run-area';
import { MilestoneDigestStore } from '../progress-story';
import { ProgressStoryComponent } from '../progress-story/lazy';
import { BenchBoardComponent } from '../bench-board';
import { JournalPageComponent } from '../journal';
import { WorkspaceJourneysComponent } from '../project-cycle-time';
import { WorkspaceWikiComponent } from './components/workspace-wiki/workspace-wiki.component';
import { FilterSelectComponent } from '../../components/filter-select/filter-select.component';
import { UsageDetailSurfaceComponent } from '../usage-cockpit/lazy';
import { WorkspaceQuotaBannerComponent } from '../quota';
import { AccountControlComponent } from '../shell';
import { EnvironmentFlowComponent } from './components/environment-flow/environment-flow.component';
import { WorkspaceDeploymentDashboardComponent } from '../deployments';
import { CapacityLineComponent } from '../board/components/capacity-line/capacity-line.component';
import { DevelopStateIndicatorComponent } from './components/develop-state-indicator/develop-state-indicator.component';
import { LiveStateControlComponent } from './components/live-state-control/live-state-control';
import { ElevationControlComponent } from './components/elevation-control/elevation-control';
import { AttentionControlComponent } from './components/attention-control/attention-control';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { sumSentence, summarizeOpenWork } from '../../models/work-lanes';
import { sidebarCounts } from './services/sidebar-counts';
import { StyleSystemComponent } from './components/style-system/style-system.component';
import { StudioSidebarComponent, type StudioNavCount } from './components/studio-sidebar/studio-sidebar';
import { PROJECT_SETTINGS_TOPICS } from '../../models/project-settings-topic.model';
import { resolveStudioNav, studioNavItem, studioNavStartTarget, workspaceSettingsPageTitle, type StudioNavItemId, type StudioNavTarget } from './studio-nav.model';
import { withRouteSegment } from '../../core/navigation/url-hash.util';
import { OrchestratorPanelStateService } from '../orchestrator';
import type { WorkspaceSettingsSection } from '../../core/workspace/workspace-overlays.service';
import type { MagazineChild } from '../magazine/magazine-view/magazine-view';
import { buildExplorerWorkspaceGroups } from './studio-shell.workspace-groups';
const SETTINGS_TOPIC_TABS: readonly PaneTabDef[] = PROJECT_SETTINGS_TOPICS.map(topic => ({
  id: topic.key, label: topic.label, testid: `studio-view-tab-${topic.key.replace('/', '-')}`,
}));

/**
 * Top-level Studio shell from prototype Increment 3 (AGT-5019): sidebar with
 * the groups Work, Context, Run and Administration, header, view bar and the
 * weekly-quota footer. One view shows at a time; the hash routes and the view
 * state service keep history and deep links.
 *
 * Existing feature components (`<app-job-column>`, `<app-job-detail>`, …)
 * render inside the view area unchanged; this component is a wrapper, not a
 * rewrite. The sidebar-to-view mapping lives in `studio-nav.model.ts`.
 */
@Component({
  selector: 'app-studio-shell',
  standalone: true,
  imports: [CountBadgeComponent, NgComponentOutlet, NgTemplateOutlet, ChatViewComponent, StyleSystemComponent, OfflineBannerComponent, StudioNavIconComponent, StudioIconComponent, PaneTabsComponent, StudioWelcomeComponent, StudioSidebarComponent, MenuComponent, TooltipDirective, GlobalSearchComponent, StudioKeyboardEntryComponent, UsageDetailSurfaceComponent, WorkspaceQuotaBannerComponent, AccountControlComponent, ChatSessionsPanelComponent, EnvironmentFlowComponent, WorkspaceDeploymentDashboardComponent, DevelopStateIndicatorComponent, CapacityLineComponent, ElevationControlComponent, AttentionControlComponent, DecisionsAreaComponent, WorkOverviewComponent, WorkProjectsComponent, WorkWorkspacesComponent, ProgressStoryComponent, JournalPageComponent, BenchBoardComponent, WorkspaceJourneysComponent, WorkspaceWikiComponent, FilterSelectComponent, RunAreaComponent, DecisionRecordViewComponent, GoalPageComponent, StatusIndicatorComponent, FocusGraphComponent, UpdateVersionBadgeComponent, LiveStateControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  encapsulation: ViewEncapsulation.None,
  templateUrl: './studio-shell.component.html',
  styleUrl: './studio-shell.component.scss',
})
export class StudioShellComponent {
  readonly environmentOpen = signal(false);
  private readonly jobService = inject(TaskService);
  readonly clientService = inject(ClientService);
  /**
   * Backend-known project names (from the WatchPaths config), so projects with zero working-set
   * jobs still appear in the picker / explorer. Defaults to [] so legacy hosts that don't pass
   * it keep their job-derived behaviour.
   */
  readonly knownProjectNames = input<readonly string[]>([]);
  readonly runSecurityContent = input<TemplateRef<unknown> | null>(null);
  readonly runInfrastructureContent = input<TemplateRef<unknown> | null>(null);
  readonly openTaskProjectName = input<string | null>(null);
  /**
   * AGT-5021: the open task renders its own header (key, title, way back).
   * While the task is still loading or failed to load, the view bar names it.
   */
  readonly taskHeaderShown = input(false);
  readonly pickupModes = input<Readonly<Record<string, ProjectPickupMode>>>({});

  /** Backend WatchPaths feeding the rename-stable `projectStorageByName` join
   *  (a row's storage == registry `storageLocation`, stable across rename). */
  readonly projectWatchPaths = input<readonly WatchPathEntry[]>([]);
  /** Emitted after a delete so the host re-pulls WatchPaths + refreshes. */
  readonly projectDeleted = output<void>();
  private readonly tabState = inject(StudioTabStateService);
  private readonly projectHubUrls = inject(ProjectHubUrlService);
  readonly panelState = inject(StudioPanelStateService);
  /** Drives the protocol-pane telemetry chips (`studio--telemetry-open`). */
  readonly featureFlags = inject(FeatureFlagsService);
  private readonly chatPanel = inject(OrchestratorPanelStateService);
  private readonly jobSelection = inject(TaskSelectionService);
  readonly uiPrefs = inject(UiPreferencesService);
  readonly boardFilters = inject(BoardFiltersService);
  private readonly workspaceManager = inject(WorkspaceManagerService);
  private readonly workspaceOverlays = inject(WorkspaceOverlaysService);
  private readonly projectLookup = inject(ProjectLookupService);
  protected readonly r3 = inject(R3CountsService);
  private readonly operatorAttention = inject(OperatorAttentionService);
  readonly attentionItems = this.operatorAttention.items;
  private readonly milestoneDigest = inject(MilestoneDigestStore);
  readonly attentionControl = viewChild<AttentionControlComponent>('attentionControl');
  private readonly decisionsArea = viewChild<DecisionsAreaComponent>('decisionsArea');
  readonly activeDesk = computed(() => this.decisionsArea()?.desk() ?? null);
  protected readonly allProjectsBoardName = ALL_PROJECTS_BOARD_NAME;
  private readonly themeService = inject(ThemeService);
  readonly orchestratorFeed = inject(OrchestratorFeedStore);
  private readonly authSession = inject(AuthSessionState);
  /** The deploy identity chip shows only where the update service has a source. */
  readonly deployIdentityAvailable = inject(UpdateClientService).enabled;
  openTeam(): void { this.tabState.open({ kind: 'team', teamMemberId: null }); }
  openInstallationMagazine(): void { this.tabState.open({ kind: 'magazine', scope: 'installation', label: 'Installation' }); }
  magazineLabel(tab: MagazineTab): string {
    if (tab.scope === 'installation') return 'Installation';
    if (tab.scope.startsWith('workspace:')) {
      return this.registryWorkspaces().find(workspace => `workspace:${workspace.id}` === tab.scope)?.displayName
        ?? tab.label ?? 'Workspace';
    }
    return this.registryProjects().find(project => `project:${project.id}` === tab.scope)?.displayName
      ?? tab.label ?? 'Project';
  }
  magazineProjects(): MagazineChild[] { return this.registryProjects().map(project => ({ scope: `project:${project.id}`, label: project.displayName })); }
  magazineChildren(scope: string): MagazineChild[] {
    if (scope === 'installation') return this.registryWorkspaces().map(ws => ({ scope: `workspace:${ws.id}`, label: ws.displayName }));
    if (scope.startsWith('workspace:')) return this.registryProjects().filter(project => project.workspaceId === scope.slice(10)).map(project => ({ scope: `project:${project.id}`, label: project.displayName }));
    return [];
  }
  readonly activeTab = this.tabState.activeTab;
  readonly goalsViewActive = computed(() => {
    const tab = this.activeTab();
    return tab?.kind === 'goal' || tab?.kind === 'team' && /^goals(?::.+)?$/.test(tab.teamMemberId ?? '');
  });
  readonly structureComponent = signal<Type<unknown> | null>(null);

  readonly magazineComponent = signal<Type<unknown> | null>(null);
  readonly teamComponent = signal<Type<unknown> | null>(null);
  private readonly teamLoader = effect(() => { if (this.activeTab()?.kind === 'team' && !this.teamComponent()) void import('../team-member-team/team-member-team-view/team-member-team-view').then(m => this.teamComponent.set(m.TeamMemberTeamViewComponent)); });
  private readonly magazineLoader = effect(() => {
    if (this.activeTab()?.kind === 'magazine' && !this.magazineComponent())
      void import('../magazine/magazine-view/magazine-view').then(m => this.magazineComponent.set(m.MagazineViewComponent));
  });
  private readonly structureLoader = effect(() => {
    if (this.activeTab()?.kind === 'structure' && !this.structureComponent())
      void import('../structure/structure-view/structure-view.component').then(m => this.structureComponent.set(m.StructureViewComponent));
  });
  @HostListener('keydown', ['$event'])
  onDocumentHistoryShortcut(event: KeyboardEvent): void {
    if (!event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return;
    const target = event.target as HTMLElement | null;
    if (target?.matches('input, textarea, select, [contenteditable="true"]')) return;
    const active = this.activeTab();
    if (active?.kind !== 'workbench' && !(active?.kind === 'hub' && active.section === 'wiki')) return;
    event.preventDefault();
    this.projectHubUrls.navigateDocumentHistory(event.key === 'ArrowLeft' ? -1 : 1);
  }

  readonly globalSearchOpen = signal(false);
  private readonly breakpoints = inject(BreakpointObserver);
  readonly compactHeader = toSignal(
    this.breakpoints.observe('(width < 768px)').pipe(map(state => state.matches)),
    { requireSync: true },
  );
  readonly headerMoreOpen = signal(false);
  /**
   * Drives the "moon / sun" icon in the titlebar. Theme is owned by the global
   * {@link ThemeService} (AGT-2035) so this quick-toggle and the Appearance
   * settings row stay in sync; the shell just re-exposes the read signal.
   */
  readonly theme = this.themeService.theme;
  /** Light, dark or system; the desktop account menu sets it (AGT-5402). */
  readonly themePreference = this.themeService.preference;

  /** Bubbles to app.ts so the parent can flip the orchestrator side
   *  sheet open without the shell needing a reference to it. */
  readonly chatToggle = output<void>();
  /** AGT-5394: "Phone view" in the compact header's More menu opens `#/m/today`. */
  readonly phoneViewRequested = output<void>();
  /** AGT-5495: the sub-apps the More menu lists after the phone view; wider headers list them in the account menu. */
  readonly subApps = inject(SUB_APP_MENU);
  readonly toggleAuto = output<string>();
  readonly headerCockpit = new StudioHeaderCockpit(this);

  /** Project picker dropdown open state. */
  readonly pickerOpen = signal(false);
  readonly workspacePickerOpen = signal(false);

  togglePickerMenu(ev: Event): void {
    this.headerMoreOpen.set(false);
    this.workspacePickerOpen.set(false);
    ev.stopPropagation();
    this.pickerOpen.update(v => !v);
  }
  closePickerMenu(): void { this.pickerOpen.set(false); }

  toggleWorkspacePicker(ev: Event): void {
    ev.stopPropagation();
    this.closePickerMenu();
    this.workspacePickerOpen.update(open => !open);
  }

  onWorkspacePickerItemClick({ id }: MenuItemClickEvent): void {
    if (id === WORKSPACES_OVERVIEW_ID) this.openWorkspaces();
    else this.pickWorkspace(id === '__all__' ? '' : id);
  }

  /** AGT-5561: every workspace as a tile, whatever the header scope. */
  openWorkspaces(): void {
    this.workspacePickerOpen.set(false);
    this.tabState.open({ kind: 'welcome', page: 'workspaces' });
  }

  pickWorkspace(workspaceId: string): void {
    this.workspacePickerOpen.set(false);
    this.workspaceScope.select(workspaceId);
    if (workspaceId && this.activeProjectName() && this.projectWorkspaceId() !== workspaceId) {
      this.pickProject(null);
    }
  }

  /**
   * Centralised click handler for project-picker entries. `name === null`
   * means "All projects" (clears the active project filter); otherwise the
   * named project becomes the active board. `openHub` flag promotes the
   * click to a Deck open (double-click affordance).
   */
  pickProject(name: string | null, openHub = false): void {
    this.closePickerMenu();
    const active = this.activeTab();
    // AGT-5022: on Instructions the picker chooses the project the instructions are shown for.
    if (active?.kind === 'workspace-settings' && this.workspaceOverlays.section() === 'prompts' && !openHub) {
      this.openInstructions(name);
      return;
    }
    if (!openHub && this.openProjectView(active, name)) return;
    if (name === null) { this.openBoard('__all__'); return; }
    if (openHub) { this.openHub(name); return; }
    if (active?.kind === 'hub') {
      this.tabState.open({ kind: 'hub', projectName: name, section: active.section });
      return;
    }
    this.openBoard(name);
  }

  /**
   * AGT-5116: on Goals, Insights, Wiki, Progress & Story and the Journal the picker keeps
   * the view; All projects opens its workspace-wide form. False on other views.
   */
  private openProjectView(active: StudioTab | null, name: string | null): boolean {
    const view = active?.kind === 'goal' || active?.kind === 'team' && /^goals(?::.+)?$/.test(active.teamMemberId ?? '') ? 'goals'
      : active?.kind === 'welcome' && (active.page === 'progress' || active.page === 'journal' || active.page === 'insights' || active.page === 'wiki') ? active.page
      : active?.kind === 'hub' && (active.section === 'cycle-time' || active.section === 'wiki') ? (active.section === 'wiki' ? 'wiki' : 'insights')
      : null;
    if (!view) return false;
    if (view === 'progress') this.openProgress(name);
    else if (view === 'journal') this.openJournal(name);
    else if (view === 'goals') this.openGoals(name);
    else if (view === 'wiki') this.tabState.open(name ? { kind: 'hub', projectName: name, section: 'wiki' } : { kind: 'welcome', page: 'wiki' });
    else this.tabState.open(name ? { kind: 'hub', projectName: name, section: 'cycle-time' } : { kind: 'welcome', page: 'insights' });
    return true;
  }

  /** Closes the picker when the user clicks anywhere else in the document. */
  @HostListener('document:click')
  onDocumentClick(): void {
    this.workspacePickerOpen.set(false);
    this.closePickerMenu();
  }

  /**
   * Active project for the picker — derived from the active tab / board.
   * `null` means the user is in "All projects" mode (workspace-wide).
   */
  readonly activeProjectName = computed<string | null>(() => {
    const tab = this.activeTab();
    if (!tab) return null;
    if (tab.kind === 'board') return tab.projectName === '__all__' ? null : tab.projectName;
    if (tab.kind === 'workbenches' || tab.kind === 'graph') return tab.projectName;
    return this.currentProjectName();
  });

  readonly activeProjectInitial = computed<string>(() => {
    const name = this.activeProjectName();
    if (!name) return '';
    return projectIdentity(name).initial;
  });

  readonly activeProjectColor = computed<string>(() => {
    const name = this.activeProjectName();
    if (!name) return 'var(--studio-fg-muted)';
    return projectIdentity(name).color;
  });

  readonly activeProjectTotalJobs = computed<number>(() => {
    const name = this.activeProjectName();
    if (!name) return 0;
    return this.projectRows().find(r => r.name === name)?.totalJobs ?? 0;
  });

  /** The project whose pickup mode is known (AGT-5403): "Manual" is a fact only from its settings or the runner status. */
  protected readonly autoToggleProject = computed(() => {
    const name = this.activeProjectName();
    return name && (this.pickupModes()[name] || this.jobService.runnerRead.loadedAt() !== null) ? name : null;
  });

  autoModeFor(name: string): string {
    return projectRunnerMode(name, this.pickupModes(), this.jobService.runnerStatus().projects);
  }

  /** Short label for the auto-mode chip ("auto", "single", "paused", "manual"). */
  autoModeLabelFor(name: string): string {
    const mode = this.autoModeFor(name);
    switch (mode) {
      case 'auto-continuous': return 'Auto';
      case 'auto-single':     return 'Auto · 1';
      case 'paused':          return 'Paused';
      default:                return 'Manual';
    }
  }

  autoToggleTooltip(name: string): string {
    const mode = this.autoModeFor(name);
    if (mode === 'auto-continuous' || mode === 'auto-single') {
      return `Auto-pickup is on for ${name} — click to pause.`;
    }
    return `Auto-pickup is paused for ${name} — click to enable.`;
  }

  /**
   * F47 / ADR-0042 — registry-backed workspace list rendered by the
   * Settings panel "Workspaces" section. F45b mutation surface lives
   * inline in this component: see `createRegistryWorkspace`,
   * `renameRegistryWorkspace`, `editRegistryWorkspaceColor`,
   * `moveRegistryWorkspace`, `deleteRegistryWorkspace`.
   */
  readonly registryWorkspaces = signal<readonly RegistryWorkspaceListItem[]>([]);
  readonly registryProjects = signal<readonly RegistryProjectSummary[]>([]);
  readonly archivedRegistryProjects = signal<readonly RegistryProjectSummary[]>([]);
  readonly archivedProjectNames = computed(() => new Set(this.archivedRegistryProjects().map(project => project.displayName)));
  readonly activeArchivedProjectName = computed(() => archivedTabProject(this.activeTab(),
    this.openTaskProjectName(), this.currentProjectName(), this.archivedRegistryProjects()));
  readonly registryWorkspacesLoading = signal(false);
  readonly registryWorkspacesError = signal<string | null>(null);
  /** True once a registry load answered, with data or an error. */
  private readonly registryLoaded = signal(false);
  readonly productNoProjectMessage = PRODUCT_NO_PROJECT_MESSAGE;
  /** AGT-3668: one sentence instead of an empty tree and picker; a Product session whose registry lists nothing also counts. */
  readonly productWithoutProject = computed(() => this.authSession.withoutProject() || (this.authSession.productSession()
    && this.registryLoaded() && !this.registryWorkspacesLoading() && !this.registryProjects().length && !this.projectRows().length));
  /**
   * Load the registry workspaces on boot (header breadcrumb, quota, scoped
   * project ids) and re-pull whenever the Projects or Workspaces page opens, so a
   * mutation from another browser tab is reflected without a full reload.
   * Registry *management* lives in the consolidated settings view (AGT-2035),
   * which loads its own copy.
   */
  private readonly loadRegistryWorkspacesFx = effect(() => {
    const tab = this.activeTab();
    if (!(tab?.kind === 'welcome' && (tab.page === 'projects' || tab.page === 'workspaces')) && this.registryLoaded()) return;
    untracked(() => this.reloadRegistryWorkspaces());
  });

  /** Reload the registry workspace list whenever the create-dialog or
   *  delete path bumps the counter via WorkspaceManagerService. */
  private readonly registryChangedFx = effect(() => {
    const rev = this.workspaceManager.registryChanged() + this.projectLookup.reloadRequested();
    if (rev === 0) return;
    untracked(() => this.reloadRegistryWorkspaces());
  });

  /** Retarget open project-keyed tabs before the registry refresh purges stale names. */
  private readonly projectRenamedFx = effect(() => {
    const rename = this.workspaceManager.projectRenamed();
    if (!rename) return;
    this.tabState.renameProject(rename.previousName, rename.currentName);
  });

  private readonly destroyRef = inject(DestroyRef);
  private registryRequest?: Subscription;

  reloadRegistryWorkspaces(): void {
    this.registryRequest?.unsubscribe();
    this.registryWorkspacesLoading.set(true);
    this.registryWorkspacesError.set(null);
    this.registryRequest = forkJoin({
      workspaces: this.jobService.getRegistryWorkspaces({ includeArchived: true }),
      projects: this.jobService.getRegistryProjects({ includeArchived: true }),
    }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: ({ workspaces: ws, projects }) => {
        this.registryWorkspaces.set(activeRegistryWorkspaces(ws ?? []));
        this.registryProjects.set((projects ?? []).filter(project => !project.archived));
        this.archivedRegistryProjects.set((projects ?? []).filter(project => project.archived));
        this.operatorAttention.setArchivedProjects(this.archivedRegistryProjects().map(project => project.displayName));
        this.projectLookup.setWorkspaces(this.registryWorkspaces());
        this.registryWorkspacesLoading.set(false);
        this.registryLoaded.set(true);
      },
      error: (err: unknown) => {
        this.registryWorkspacesError.set(requestErrorMessage(err));
        this.projectLookup.registryRead.fail();
        this.registryWorkspacesLoading.set(false);
        this.registryLoaded.set(true);
      },
    });
  }

  /** All jobs, grouped under their project. */
  readonly grouped = this.jobService.grouped;
  readonly globalSearchTasks = computed(() => flattenGrouped(this.grouped()));

  /**
   * Group picker rows by registry membership with rename-stable row identities.
   * A project URL takes precedence over a workspace selection. Unscoped pages
   * keep the last selection so the picker can be used from any view.
   */
  private readonly pickerGroups = computed(() => buildExplorerWorkspaceGroups(
    this.projectRows(), this.registryWorkspaces(), this.registryProjects(),
    this.projectStorageByName(), this.activeProjectName(),
  ));
  private readonly pickerProjects = computed(() => this.pickerGroups().flatMap(group => group.projects));
  readonly pickerProject = computed(() => this.pickerProjects().find(project => project.name === this.activeProjectName()));
  readonly projectWorkspaceId = computed(() => this.pickerProject()?.workspaceId ?? null);
  readonly activeProjectPickerLabel = computed(() => {
    const project = this.pickerProject();
    return project ? projectPickerLabel(project) : this.activeProjectName() ?? 'All projects';
  });
  private readonly workspaceScope = inject(WorkspaceScopeService);
  /** A project URL shows its own workspace; other pages show the chosen scope (AGT-5115). */
  readonly workspaceScopeId = computed<string>(() => {
    if (this.activeProjectName()) {
      const workspaceId = this.projectWorkspaceId();
      return this.registryWorkspaces().find(workspace => workspace.id === workspaceId)?.id ?? '';
    }
    return this.workspaceScope.workspaceId();
  });
  /** Opening a project of another workspace makes that workspace the scope of the views. */
  private readonly followProjectWorkspace = effect(() => {
    const workspaceId = this.projectWorkspaceId();
    if (workspaceId && this.registryWorkspaces().some(workspace => workspace.id === workspaceId)
      && untracked(() => this.workspaceScope.workspaceId()) !== workspaceId) {
      untracked(() => this.workspaceScope.select(workspaceId));
    }
  });
  readonly activeWorkspaceName = computed(() =>
    this.registryWorkspaces().find(workspace => workspace.id === this.workspaceScopeId())?.displayName ?? 'All workspaces'
  );
  readonly workspacePickerItems = computed(() => buildWorkspacePickerItems(this.registryWorkspaces(), this.workspaceScopeId()));
  /** AGT-5561: the Workspaces page, opened from the workspace name. */
  readonly workspacesVisible = computed(() => {
    const tab = this.activeTab();
    return tab?.kind === 'welcome' && tab.page === 'workspaces' && !this.productWithoutProject();
  });
  /** The place shows the workspace while the registry has one; the compact header leaves it to the navigation. */
  protected readonly workspacePlaceAvailable = computed(() => this.registryWorkspaces().length > 0 && !this.productWithoutProject());

  /** Picker and welcome rows include known projects with no open tasks,
   * exclude task archive lane counts, and omit archived registry projects. */
  readonly projectRows = computed<ProjectSidebarRow[]>(() => {
    return visibleProjectRows(this.grouped(), this.knownProjectNames(),
      this.currentProjectName(), this.archivedProjectNames());
  });

  /** Row name → resolved storage path for the picker's rename-stable join. */
  readonly projectStorageByName = computed<ReadonlyMap<string, string>>(() => {
    const map = new Map<string, string>();
    for (const wp of this.projectWatchPaths()) {
      if (wp.name && wp.path) map.set(wp.name, wp.path);
    }
    return map;
  });

  /** Project display name → registry shortCode (e.g. "Agent Software Studio"
   *  → "ASS"), used to keep project-scoped tab titles short and scannable. */
  readonly projectShortCodeByName = computed<ReadonlyMap<string, string>>(() => {
    const map = new Map<string, string>();
    for (const ws of this.registryWorkspaces()) {
      for (const p of ws.projects) {
        if (p.displayName && p.shortCode) map.set(p.displayName, p.shortCode);
      }
    }
    return map;
  });

  /** Project name driving the currently open Board tab (or null when none). */
  readonly activeBoardProject = computed<string | null>(() => {
    const tab = this.activeTab();
    if (tab?.kind === 'board') return tab.projectName === '__all__' ? null : tab.projectName;
    return null;
  });

  /**
   * The project the user is contextually "in" — drives the active titlebar
   * pill and the default project for sidebar CTAs. Board/Deck tabs name a
   * project directly; a Task tab reports the scope it was opened in, so a card
   * opened from the All-projects board stays workspace-wide (AGT-2692) while
   * the detail still loads its own project's data; Activity tabs and
   * Diff/Welcome resolve through the job index or fall back to no project.
   */
  readonly currentProjectName = computed<string | null>(() => {
    const tab = this.activeTab();
    if (!tab) return null;
    if (tab.kind === 'board') return tab.projectName === ALL_PROJECTS_BOARD_NAME ? null : tab.projectName;
    if (tab.kind === 'workbenches' || tab.kind === 'graph') return tab.projectName;
    if (tab.kind === 'hub') return tab.projectName;
    if (tab.kind === 'workbench') return tab.projectName;
    if (tab.kind === 'task') {
      return taskTabProjectScope(tab, key => this.findJob(key)?.projectName) ?? null;
    }
    if (tab.kind === 'activity') return this.findJob(tab.taskKey)?.projectName ?? null;
    if (tab.kind === 'workspace-settings' && this.workspaceOverlays.section() === 'prompts') {
      // AGT-5022: the Instructions page carries the picked project in its route.
      const slug = this.workspaceOverlays.instructionsProject();
      return slug ? this.knownProjectNames().find(name => studioProjectSlug(name) === slug) ?? null : null;
    }
    if (tab.kind === 'welcome' && (tab.page === 'progress' || tab.page === 'journal')) return tab.projectName ?? null;
    return null;
  });

  /**
   * AGT-5026: the Progress & Story digest and its sidebar badge follow the
   * scoped project. With All projects (`#/progress`) they cover every project
   * of the header workspace (AGT-5116). Owner and operator sessions only; the
   * item is theirs.
   */
  private readonly milestoneProjectFx = effect(() => {
    const operator = this.headerCockpit.shellAccess.operator();
    const project = this.activeProjectName();
    const projects = this.workspaceScope.projects().map(entry => entry.displayName);
    untracked(() => {
      if (!operator) this.milestoneDigest.setProject(null);
      else if (project) this.milestoneDigest.setProject(project);
      else this.milestoneDigest.setWorkspace(projects);
    });
  });

  private readonly feedSeenFx = effect(() => {
    this.orchestratorFeed.freshAlertCount();
    if (this.activeTab()?.kind !== 'feed') return;
    untracked(() => this.orchestratorFeed.markAlertsSeen());
  });

  openBoard(projectName: string): void {
    this.tabState.open({ kind: 'board', projectName });
  }

  openDeploymentDashboard(): void { this.tabState.open({ kind: 'deployment-dashboard' }); }
  openStructure(): void { this.tabState.open({ kind: 'structure' }); }

  openProjectDeployment(projectName: string): void {
    this.tabState.open({ kind: 'hub', projectName, section: 'deployment' });
  }

  openDeliveryCard(key: string): void {
    const card = this.jobService.jobs().find(job =>
      (job.displayKey ?? job.taskKey).toLowerCase() === key.toLowerCase());
    if (card) this.openTask(card);
  }

  openFeed(): void {
    this.orchestratorFeed.markAlertsSeen();
    this.tabState.open({ kind: 'feed' });
  }


  openTask(job: TaskInfo): void {
    this.tabState.open({ kind: 'task', taskKey: job.taskKey });
    // Keep the legacy TaskSelectionService in sync so the embedded
    // <app-job-detail> can pick the job up by reading the selected signal.
    this.jobSelection.openDetailAfterPaint(job);
  }

  openHub(projectName: string): void {
    // Clicking "Project" is an explicit request for the Overview rail, even
    // when the Deck tab is already open on another section (e.g. Wiki). We
    // pass section=overview rather than leaving it undefined so the intent is
    // unambiguous and re-opening moves the rail back to Overview.
    this.tabState.open({ kind: 'hub', projectName, section: 'overview' });
  }

  openWorkbenches(projectName: string | null): void {
    this.tabState.open({ kind: 'workbenches', projectName });
  }

  readonly projectPickerItems = computed<readonly MenuItem[]>(() => {
    const projects = this.pickerProjects();
    const scope = this.compactHeader() ? '' : this.workspaceScopeId();
    const rows = scope ? projects.filter(project => project.workspaceId === scope) : projects;
    return buildProjectPickerItems({
      rows,
      totalProjectJobs: rows.reduce((sum, project) => sum + project.totalJobs, 0),
      allProjectsActive: this.activeBoardProject() === null && this.activeTab()?.kind === 'board',
      activeTabKind: this.activeTab()?.kind,
      activeProjectId: this.pickerProject()?.projectId ?? null,
    });
  });
  onProjectPickerItemClick(ev: MenuItemClickEvent): void {
    this.pickProject(ev.id === '__all__' ? null : ev.id);
  }

  // ---- Increment 3 sidebar navigation (AGT-5019) ----------------------

  readonly taskReading = inject(TaskReadingService);
  readonly chatOpen = this.chatPanel.open;
  private readonly chatDockView = computed(() => {
    const key = this.tabState.activeKey();
    return this.activeTab()?.kind === 'workspace-settings' ? `${key}:${this.workspaceOverlays.section()}` : key;
  });
  private readonly closeChatDockOnNavigation = effect(() => {
    this.chatDockView();
    untracked(() => {
      if (this.chatOpen()) this.chatPanel.closeOnNavigation();
    });
  });
  readonly chatView = viewChild<ChatViewComponent>('chatView');
  readonly chatVisible = computed(() => {
    const tab = this.activeTab();
    return tab?.kind === 'welcome' && tab.page === 'chat' && !this.productWithoutProject();
  });
  /** Sidebar item and view tab that own the active view. */
  readonly navLocation = computed(() => {
    const tab = this.activeTab();
    return resolveStudioNav(tab, this.workspaceOverlays.section(),
      tab?.kind === 'hub' ? resolveProjectSection(tab.section).rail : null);
  });
  readonly activeNavItem = computed(() => studioNavItem(this.navLocation().item));
  /** AGT-5459: the open topic of a project's settings; its topics are the tabs of the view bar. */
  readonly settingsTopic = computed(() => {
    const tab = this.activeTab();
    const rail = tab?.kind === 'hub' ? resolveProjectSection(tab.section).rail : null;
    return PROJECT_SETTINGS_TOPICS.find(topic => topic.key === rail)?.key ?? null;
  });
  readonly areaViews = computed<readonly PaneTabDef[]>(() => this.settingsTopic() ? SETTINGS_TOPIC_TABS : this.activeNavItem().operatorOnly && !this.headerCockpit.shellAccess.operator()
    ? []
    : this.activeNavItem().views.map(view => ({ id: view.id, label: view.label, testid: `studio-view-tab-${view.id}`,
      badge: this.activeNavItem().id === 'decisions'
        ? this.decisionViewCount(view.id) : undefined,
      badgeSlot: this.activeNavItem().id === 'decisions' && ['needs', 'log', 'changes'].includes(view.id) })));

  private decisionViewCount(view: string): number | undefined {
    if (view === 'needs') return this.decisionsKnown() ? this.r3.counts().decisionsTotal : undefined;
    if (view === 'log' || view === 'changes') return this.decisionsArea()?.tabCounts()[view];
    return undefined;
  }

  /** AGT-5403: a counter is absent until its source answered. */
  protected readonly boardKnown = computed(() => this.workspaceScope.boardRead.loadedAt() !== null);
  private readonly decisionsKnown = computed(() => this.r3.decisionsRead.loadedAt() !== null);
  protected readonly decisionLaneSum = computed(() => {
    if (!this.decisionsKnown()) return null;
    const { escalatedCount, humanReviewCount, pendingReleaseCount } = this.r3.counts();
    return sumSentence([
      { label: laneName(TaskState.Escalated), value: escalatedCount },
      { label: laneName(TaskState.HumanReview), value: humanReviewCount },
      ...(pendingReleaseCount ? [{ label: 'Pending releases', value: pendingReleaseCount }] : []),
    ]);
  });
  readonly styleSystemVisible = computed(() => this.navLocation().item === 'style-system'
    && this.headerCockpit.shellAccess.operator());
  private readonly catalogueCounts = sidebarCounts({
    available: computed(() => !this.productWithoutProject()),
    operator: this.headerCockpit.shellAccess.operator,
    project: this.activeProjectName,
    goalsProjects: computed(() => this.navGoalsProjects(), { equal: sameProjects }),
    item: computed(() => this.navLocation().item),
  });
  private readonly dossierCatalogue = inject(DossierCatalogueService);
  private readonly loadDocumentCounts = effect(() => {
    if (!this.productWithoutProject()) untracked(() => this.dossierCatalogue.ensureLoaded().subscribe());
  });

  /**
   * Decisions shows the Needs you count: the same rows as the Decision desk (R3), tinted only when nonzero (R4).
   * Progress & Story shows the scoped project's unread milestones, never tinted: reading them blocks nothing.
   */
  readonly navCounts = computed<Partial<Record<StudioNavItemId, StudioNavCount>>>(() => {
    const counts: Partial<Record<StudioNavItemId, StudioNavCount>> = {};
    if (!this.productWithoutProject()) {
      const project = this.activeProjectName();
      if (this.boardKnown()) counts.taskboard = { value: summarizeOpenWork(project ? this.grouped() : this.workspaceScope.grouped(), project).total, acute: false };
      const catalogues = {
        documents: this.r3.counts().activeDocsCount,
        goals: this.catalogueCounts.goals(),
        instructions: this.catalogueCounts.instructions(),
      } as const;
      for (const id of ['documents', 'goals', 'instructions'] as const) {
        const value = catalogues[id];
        if (value !== undefined) counts[id] = { value, acute: false };
      }
    }
    if (!this.headerCockpit.shellAccess.operator()) return counts;
    if (this.decisionsKnown()) {
      const count = this.r3.counts().decisionsTotal;
      counts.decisions = { value: count, acute: count > 0 };
    }
    const unread = this.milestoneDigest.unreadCount();
    if (unread > 0) counts.progress = { value: unread, acute: false };
    return counts;
  });
  /** The start page before any view is open, and the product session without a project. */
  readonly welcomeVisible = computed(() => {
    const tab = this.activeTab();
    return tab === null
      || (this.productWithoutProject() && tab.kind !== 'decision-desk' && tab.kind !== 'decision-record');
  });
  /** AGT-5026: Progress & Story, a page of the Work group. */
  readonly progressVisible = computed(() => {
    const tab = this.activeTab();
    return tab?.kind === 'welcome' && tab.page === 'progress' && !this.productWithoutProject();
  });
  /** AGT-5599: the Journal, a page of the Work group. */
  readonly journalVisible = computed(() => {
    const tab = this.activeTab();
    return tab?.kind === 'welcome' && tab.page === 'journal' && !this.productWithoutProject();
  });
  /** AGT-5182: the Benchmark board, a page of the Work group. */
  readonly benchmarkVisible = computed(() => {
    const tab = this.activeTab();
    return tab?.kind === 'welcome' && tab.page === 'benchmark' && !this.productWithoutProject();
  });
  /** AGT-5023: the Run pages Development, Delivery and Operations, owner and operator sessions only. */
  readonly runPage = computed<RunPageTab | null>(() => {
    const tab = this.activeTab();
    if (tab?.kind !== 'welcome' || this.productWithoutProject()) return null;
    return tab.page === 'development' || tab.page === 'delivery' || tab.page === 'operations' ? tab : null;
  });
  /** AGT-5020: the Overview item and `#/overview` open the Increment 3 Overview across all projects. */
  readonly overviewVisible = computed(() => {
    const tab = this.activeTab();
    return tab?.kind === 'welcome' && !tab.page && !this.productWithoutProject();
  });
  readonly viewHeading = viewChild<ElementRef<HTMLElement>>('viewHeading');
  readonly viewTitle = computed(() => {
    const tab = this.activeTab();
    if (tab?.kind === 'board') return 'Taskboard';
    return tab ? truncateTabTitle(this.tabTitle(tab), 72) : 'Overview';
  });
  readonly viewPrefix = computed(() => {
    const tab = this.activeTab();
    return tab && tab.kind !== 'board' ? this.tabPrefix(tab) : null;
  });

  private readonly moreButton = viewChild<ElementRef<HTMLButtonElement>>('moreButton');
  private readonly navMenuButton = viewChild<ElementRef<HTMLButtonElement>>('navMenuButton');
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  /** Phone drawer: opens over the view and takes focus to its first item. */
  openMobileNav(): void {
    this.headerMoreOpen.set(false);
    this.panelState.setMobileNavOpen(true);
    setTimeout(() => this.host.nativeElement.querySelector<HTMLElement>('.studio-nav__item')?.focus());
  }

  closeMobileNav(): void {
    if (!this.panelState.mobileNavOpen()) return;
    this.panelState.setMobileNavOpen(false);
    this.navMenuButton()?.nativeElement.focus();
  }

  closeHeaderMore(): void {
    if (!this.compactHeader() || !this.headerMoreOpen()) return;
    this.headerMoreOpen.set(false);
    this.moreButton()?.nativeElement.focus();
  }

  openHeaderSearch(): void {
    this.closeHeaderMore();
    this.globalSearchOpen.set(true);
  }

  openHeaderDecisions(): void {
    this.headerMoreOpen.set(false);
    this.onNavItem('decisions');
    afterNextRender(() => this.activeDesk()?.focusSelection(), { injector: this.injector });
  }

  @HostListener('document:keydown.escape')
  onEscape(): void {
    this.closeMobileNav();
    this.closeHeaderMore();
  }

  onNavItem(id: StudioNavItemId): void {
    this.panelState.setMobileNavOpen(false);
    if (this.chatOpen()) this.chatPanel.setOpen(false);
    this.openNavTarget(studioNavStartTarget(id));
  }

  onAreaView(viewId: string): void {
    const tab = this.activeTab();
    if (this.settingsTopic() && tab?.kind === 'hub') {
      this.tabState.open({ kind: 'hub', projectName: tab.projectName, section: viewId });
      return;
    }
    const target = this.activeNavItem().views.find(view => view.id === viewId)?.target;
    if (target) this.openNavTarget(target);
  }

  /** The Project filter of Progress & Story and of the Journal: the header workspace's projects, and the shown project should it be elsewhere. */
  readonly projectFilterOptions = computed(() => {
    const names = this.workspaceScope.projects().map(project => project.displayName);
    const shown = this.activeProjectName();
    return (shown && !names.includes(shown) ? [...names, shown] : names).map(name => ({ value: name, label: name }));
  });

  /** Progress & Story of a project; without one, of every project in the header workspace (AGT-5116). */
  openProgress(projectName: string | null): void {
    this.tabState.open({ kind: 'welcome', page: 'progress', ...(projectName ? { projectName } : {}) });
  }

  /** The Journal of a project; without one, of the header workspace (AGT-5599). */
  openJournal(projectName: string | null): void {
    this.tabState.open({ kind: 'welcome', page: 'journal', ...(projectName ? { projectName } : {}) });
  }

  /** Project a project-bound sidebar view opens: the scoped project, else the first project. */
  private navProject(): string | null {
    return this.activeProjectName() ?? this.projectRows()[0]?.name ?? null;
  }

  /** Goals of one project, or with All projects the goals of the workspace (AGT-5116). */
  private openGoals(projectName: string | null): void {
    const teamMemberId = projectName ? `goals:${this.projectLookup.getProjectDisplay(projectName).id ?? projectName}` : 'goals';
    this.tabState.open({ kind: 'team', teamMemberId });
  }

  /** The projects the Goals badge counts: the scoped project, else every project of the header workspace. */
  private navGoalsProjects(): readonly string[] {
    const project = this.activeProjectName();
    return project ? [this.projectLookup.getProjectDisplay(project).id ?? project] : this.workspaceScope.projects().map(entry => entry.id);
  }

  private openNavTarget(target: StudioNavTarget): void {
    switch (target.kind) {
      case 'overview': this.tabState.open({ kind: 'welcome' }); return;
      case 'feed': this.openFeed(); return;
      case 'chats': this.tabState.open({ kind: 'welcome', page: 'chats' }); return;
      case 'magazine': this.openInstallationMagazine(); return;
      case 'board': this.openBoard(this.activeProjectName() ?? ALL_PROJECTS_BOARD_NAME); return;
      case 'projects': this.tabState.open({ kind: 'welcome', page: 'projects' }); return;
      case 'workspaces': this.openWorkspaces(); return;
      case 'decisions': this.tabState.open({ kind: 'decision-desk', view: target.view }); return;
      case 'progress': this.openProgress(this.activeProjectName()); return;
      case 'journal': this.openJournal(this.activeProjectName()); return;
      case 'run': this.tabState.open(target.tab); return;
      case 'chat': this.tabState.open({ kind: 'welcome', page: 'chat' }); return;
      case 'style-system': this.tabState.open({ kind: 'welcome', page: 'style-system' }); return;
      case 'benchmark': this.tabState.open({ kind: 'welcome', page: 'benchmark' }); return;
      case 'documents': this.openDocumentBoard(); return;
      case 'wiki': {
        // AGT-5116: All projects opens the Wiki of the workspace.
        const project = this.activeProjectName();
        this.tabState.open(project ? { kind: 'hub', projectName: project, section: 'wiki' } : { kind: 'welcome', page: 'wiki' });
        return;
      }
      case 'instructions': this.openInstructions(this.activeProjectName()); return;
      case 'hub': {
        // AGT-5116: Insights journeys with All projects cover the workspace.
        if (target.section === 'cycle-time' && !this.activeProjectName()) {
          this.tabState.open({ kind: 'welcome', page: 'insights' });
          return;
        }
        const project = this.navProject();
        this.tabState.open(project ? { kind: 'hub', projectName: project, section: target.section } : { kind: 'welcome', page: 'projects' });
        return;
      }
      case 'goals': this.openGoals(this.activeProjectName()); return;
      case 'team': this.openTeam(); return;
      case 'settings': this.openWorkspaceSettingsSection(target.section); return;
      case 'deployment-dashboard': this.openDeploymentDashboard(); return;
      case 'structure': this.openStructure(); return;
      case 'environment': this.environmentOpen.set(true); return;
      case 'graph': this.headerCockpit.openGraph(); return;
    }
  }

  /** AGT-5388: like Taskboard and Wiki, Documents scopes to the open project. */
  private openDocumentBoard(): void {
    const project = this.activeProjectName();
    const route = project ? `/projects/${studioProjectSlug(project)}/workbenches?board=1` : '/workbenches?board=1';
    const target = withRouteSegment(window.location.hash, route);
    if (window.location.hash !== target) window.location.hash = target;
    else this.openWorkbenches(project);
  }

  /** AGT-5022: the Instructions page for the picked project, or for the whole workspace with All projects. */
  private openInstructions(projectName: string | null): void {
    this.workspaceOverlays.openInstructions(projectName ? studioProjectSlug(projectName) : null);
    this.tabState.open({ kind: 'workspace-settings' });
  }

  openWorkspaceSettingsSection(section: WorkspaceSettingsSection): void {
    this.workspaceOverlays.open(section);
    this.tabState.open({ kind: 'workspace-settings' });
  }

  toggleTheme(): void {
    this.themeService.toggle();
  }

  setThemePreference(preference: ThemePreference): void {
    this.themeService.set(preference);
  }

  /** Project's registry shortCode (e.g. "ASS") when known, else the full
   *  display name. Keeps project-scoped tab titles short and scannable while
   *  degrading cleanly for projects without a registry shortCode. */
  private projectShortLabel(projectName: string): string {
    return this.projectShortCodeByName().get(projectName) ?? projectName;
  }

  /** Resolve a hub tab's `section` to its rail item (label, icon). A missing
   *  or unknown section falls back to the default rail (`overview`). */
  private railItemForSection(section: string | undefined): ProjectRailItem {
    const key = resolveProjectSection(section).rail;
    return (
      PROJECT_RAIL_ITEMS.find(i => i.key === key) ??
      PROJECT_RAIL_ITEMS.find(i => i.key === DEFAULT_PROJECT_RAIL_KEY)!
    );
  }

  private projectAreaLabel(section: string | undefined): string | null {
    const rail = resolveProjectSection(section).rail;
    if (rail.startsWith('settings/')) return 'Settings';
    if (rail === 'code-quality') return 'Code quality';
    if (rail === 'deploy') return 'Deploy';
    if (rail === 'operations') return 'Operations';
    if (rail === 'studio-releases' || rail === 'releases') return 'Releases';
    return null;
  }

  tabLabel(tab: StudioTab): string {
    switch (tab.kind) {
      case 'board':
        return tab.projectName === '__all__' ? 'All projects · Board' : `${this.projectShortLabel(tab.projectName)} · Board`;
      case 'decision-record': return tab.id;
      case 'decision-desk': return 'Decisions';
      case 'feed':
        return 'Activity across projects';
      case 'magazine':
        return `${this.magazineLabel(tab)} · Magazine`;
      case 'workbenches': return 'Documents';
      case 'graph': return 'Graph';
      case 'task': {
        const job = this.findJob(tab.taskKey);
        return job?.title || job?.key || job?.id || taskIdFromKey(tab.taskKey);
      }
      case 'hub': {
        const area = this.projectAreaLabel(tab.section);
        if (area) return `${this.projectShortLabel(tab.projectName)} · ${area}`;
        if (tab.section === 'wiki' && tab.wikiTarget && tab.wikiTarget.kind !== 'overview') {
          const targetLabel = tab.wikiTarget.title || titleFromDocumentPath(tab.wikiTarget.relPath);
          return `${this.projectShortLabel(tab.projectName)} · ${targetLabel}`;
        }
        const railItem = this.railItemForSection(tab.section);
        const surfaceLabel = railItem.key === DEFAULT_PROJECT_RAIL_KEY ? 'Deck' : railItem.label;
        return `${this.projectShortLabel(tab.projectName)} · ${surfaceLabel}`;
      }
      case 'workbench':
        return tab.title || tab.workbenchId;
      case 'diff':
        return tab.commitSha;
      case 'activity': {
        const job = this.findJob(tab.taskKey);
        return `Activity · ${job?.title || job?.key || job?.id || taskIdFromKey(tab.taskKey)}`;
      }
      case 'url-preview':
        return this.findProjectUrl(tab.projectName, tab.urlId)?.label || tab.urlId;
      case 'workspace-settings': return workspaceSettingsPageTitle(this.workspaceOverlays.section());
      case 'team': return teamTabLabel(tab, this.registryProjects());
      case 'goal': return `Goal · ${tab.goalKey}`;
      case 'deployment-dashboard': return 'Deployment dashboard';
      case 'structure': return 'Structure';
      case 'welcome': return tab.page === 'projects' ? 'Projects' : tab.page === 'workspaces' ? 'Workspaces' : tab.page === 'chats' ? 'Chat sessions'
        : tab.page === 'chat' ? 'Chat' : tab.page === 'style-system' ? 'Style system'
        : tab.page === 'progress' ? 'Progress & Story' : tab.page === 'journal' ? 'Journal' : tab.page === 'benchmark' ? 'Benchmark' : tab.page === 'insights' ? 'Insights' : tab.page === 'wiki' ? 'Wiki'
        : tab.page === 'development' ? 'Development' : tab.page === 'delivery' ? 'Delivery'
        : tab.page === 'operations' ? 'Operations' : 'Overview';
      default:
        return '';
    }
  }

  /** Stable context chip shown before the tab title on the same text line. */
  tabPrefix(tab: StudioTab): string | null {
    switch (tab.kind) {
      case 'task':
        return this.findJob(tab.taskKey)?.key || taskIdFromKey(tab.taskKey);
      case 'board':
        return tab.projectName === '__all__' ? 'All' : this.projectShortLabel(tab.projectName);
      case 'hub':
        return this.projectShortLabel(tab.projectName);
      default:
        return null;
    }
  }

  /** Title portion after the prefix chip, without repeating project or task identity. */
  tabTitle(tab: StudioTab): string {
    switch (tab.kind) {
      case 'task': {
        const job = this.findJob(tab.taskKey);
        return job?.title || job?.key || job?.id || taskIdFromKey(tab.taskKey);
      }
      case 'board': return 'Board';
      case 'hub': {
        const area = this.projectAreaLabel(tab.section);
        if (area) return area;
        if (tab.section === 'wiki' && tab.wikiTarget && tab.wikiTarget.kind !== 'overview') {
          return tab.wikiTarget.title || titleFromDocumentPath(tab.wikiTarget.relPath);
        }
        const railItem = this.railItemForSection(tab.section);
        return railItem.key === DEFAULT_PROJECT_RAIL_KEY ? 'Deck' : railItem.label;
      }
      default:
        return this.tabLabel(tab);
    }
  }

  private findJob(taskKey: string): TaskInfo | null {
    const grouped = this.grouped();
    for (const lane of Object.values(grouped)) {
      for (const job of lane as TaskInfo[]) {
        if (job.taskKey === taskKey) return job;
      }
    }
    return null;
  }

  /** AGT-2067 — resolve a Project URL record (for the preview tab's label)
   *  from the already-loaded registry workspaces. Returns null until the
   *  registry has loaded or when the URL was removed from the project. */
  private findProjectUrl(projectName: string, urlId: string): RegistryProjectUrl | null {
    for (const ws of this.registryWorkspaces()) {
      for (const p of ws.projects) {
        if (p.displayName !== projectName) continue;
        const url = p.urls?.find(u => u.id === urlId);
        if (url) return url;
      }
    }
    return null;
  }

}
