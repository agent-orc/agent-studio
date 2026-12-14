import { GitHubAppService } from './features/github-app/github-app.service';
import { ShellAccessService } from './services/shell-access.service';
import { ProjectLookupService } from './services/project-lookup.service';
import {
  ChangeDetectionStrategy,
  Component,
  computed,
  effect,
  inject,
  OnInit,
  signal,
  untracked,
  viewChild,
  ViewChild,
  ViewEncapsulation,
  OnDestroy,
  afterEveryRender,
  DestroyRef,
} from '@angular/core';
import { forkJoin } from 'rxjs';
import {
  BoardFiltersService, ActiveBoardFiltersComponent,
  TaskColumnComponent,
  TagFiltersComponent, TagChipsComponent,
  LaneCollapseService,
  TypeFilterOption,
  BoardDragStateService,
  BoardMutationsService,
  CreateTaskFormService,
  BoardGroupSwitcherComponent, DELIVERY_GROUP_ID,
  buildFocusLanes,
  buildLaneGroups,
  buildProjectTokenChip,
  flattenGrouped,
  type BoardLane,
  type BoardLaneGroup,
  type ProjectRunnerIndicator,
  projectAutoInfo,
  projectRunnerIndicator,
} from './features/board';
import { BoardDocumentFocusDirective } from './features/board/document-focus/board-document-focus';
import { BoardDocumentSummaryComponent } from './features/board/document-focus/board-document-summary/board-document-summary';
import { CreateTaskDialogComponent, FiltersDropdownComponent, ProjectTabsComponent, DossierGroupBoardComponent, KanbanFilterSidesheetComponent, DeliverySectionComponent } from './features/board/lazy';
import { projectRunnerMode } from './features/studio-shell/studio-shell.auto-pickup';
import {
  TaskDetailComponent,
  DetailLoadErrorComponent,
  TaskDetailLoadSectionsComponent,
  TaskMoveRefusalComponent,
} from './features/task-detail/lazy';
import {
  TaskSelectionService,
  TriageController,
  LanePagerService,
  AcceptanceRefusalStore,
  acceptanceRefusalFor,
  acceptanceRefusalTooltip,
  overflowActionsFor,
  primaryActionForTask,
  mergeAcceptViewFor,
  acceptanceRequiresIntegration,
  acceptanceHoldReason,
  triageDecisionRefusal,
  triageDecisionRowState,
  exclusiveMenuItems,
  exclusiveTriageButton,
  ExclusiveMarkActions,
  taskDetailPrimaryShortcutTooltip,
  type MergeAcceptView,
  type TriageButton,
} from './features/task-detail/runtime';
import { AcceptanceReadinessStore } from './features/acceptance-readiness';
import {
  buildComposerLocationContext,
  OrchestratorFeedStore,
  OrchestratorPanelStateService,
  OrchestratorSideSheetHostComponent,
} from './features/orchestrator';
import { OrchestratorFeedComponent } from './features/orchestrator/lazy';
import {
  DEFAULT_PROJECT_RAIL_KEY,
  ProjectOverlaysService,
  type ProjectRailKey,
} from './features/project-detail/runtime';
import {
  StatusBarComponent, AccountControlComponent,
  WorkspaceBannerComponent,
  WorkspaceOverlaysHostComponent,
  FirstRunLaunchService,
} from './features/shell';
import { UiPreferencesService } from './core/workspace/ui-preferences.service';
import { WorkspaceManagerService } from './core/workspace/workspace-manager.service';
import { WorkspaceOverlaysService, type WorkspaceSettingsSection } from './core/workspace/workspace-overlays.service';
import {
  AutoReviewIndicatorComponent,
  OnboardProjectDialogComponent,
  StatusBarUsageHostComponent,
  WorkspaceCreateDialogComponent,
} from './features/shell/lazy';
import {
  buildDevtoolsMenuItems,
  DEVTOOLS_MENU_IDS,
} from './features/dev-tools';
import { E2ECleanupDialogComponent, TagManagerDialogComponent } from './features/dev-tools/lazy';
import { UpdateBlockModalComponent } from './features/update';
import { UpdateCenterComponent, UpdateVersionBadgeComponent } from './features/update/lazy';
import { VerboseDebugHostComponent, type VerboseDebugContext } from './features/verbose-debug/lazy';
import {
  StudioShellComponent,
  ProjectHubUrlService,
  ThemeService,
  type ShellPanesVisible,
  type StudioTabPager,
  type StudioTabTriage,
} from './features/studio-shell';
import { StudioTabStateService } from './core/navigation/studio-tab-state.service';
import { StudioPanelStateService } from './core/navigation/studio-panel-state.service';
import { studioTabKey, type StudioTab } from './core/navigation/studio-tab';
import {
  parseStudioRoute,
  navigateStudioRoute,
  replaceStudioRoute,
  replaceTaskViewRoute,
  studioRouteForTab,
  type TaskDetailRouteTab,
  type TaskInspectorRouteTab,
} from './core/navigation/studio-route';
import { studioProjectSlug } from './core/navigation/studio-project-slug.util';
import { taskTabProjectScope } from './core/navigation/task-tab-scope';
import { ProjectOverlaysComponent, ProjectUrlPreviewTabComponent, WorkbenchTabHostComponent } from './features/project-detail/lazy';
import { ProjectHubViewComponent, StudioDiffViewComponent, StudioActivityViewComponent, StudioTabActionsComponent, TaskDefaultsControlComponent } from './features/studio-shell/lazy';
import { TaskService } from './services/task.service';
import { ClientService } from './services/client.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import type { TaskDetail, TaskInfo, WatchPathEntry, CliType } from './models/task.model';
import { CLI_TYPES, TaskState } from './models/task.model';
import { laneName } from './models/lane-presentation';
import { ErrorDialogService } from './services/error-dialog.service';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import {
  cliTypeLabel as fmtCliTypeLabel,
  formatMultiplier as fmtMultiplier,
} from './services/format.util';
import { ErrorDialogComponent } from '@studio/ui/components/error-dialog/error-dialog.component';
import { ConfirmDialogComponent } from '@studio/ui/components/app-dialog/confirm-dialog/confirm-dialog.component';
import { NotificationStackComponent } from '@studio/ui/components/app-dialog/notification-stack/notification-stack.component';
import { MediaLightboxComponent } from '@studio/ui/components/media-lightbox/media-lightbox.component';
import { MediaLightboxService } from '@studio/ui/services/media-lightbox.service';
import { OfflineBannerComponent } from './components/offline-banner/offline-banner.component';
import { RecoverySignInNoticeComponent } from './components/recovery-sign-in-notice/recovery-sign-in-notice.component';
import { TerminalSignInRouteService } from './features/access';
import { TerminalSignInConfirmComponent } from './features/access/lazy';
import { PublicDemoBannerComponent } from './components/public-demo-banner/public-demo-banner.component';
import { UpdateClientService } from './services/update.service';
import { MagazineOwnerNotificationService } from './features/magazine/magazine-owner-notification.service';
import { UpdateNotificationBridge } from './services/update-notification-bridge.service';
import { projectIdentity } from './services/project-identity.util';
import { displayStateToLaneKey, allowsDragReorder } from './services/lane-sort.util';
import { buildRunActivityBadge, freshestRunInfo } from './services/run-activity.util';
import { NowTickService } from './services/now-tick.service';
import { PageContextService } from './services/page-context.service';
import { DevToolsService } from './services/dev-tools.service';
import { FeatureFlagsService } from './services/feature-flags.service';
import { TaskCompletionSoundService } from './services/task-completion-sound.service';
import { TagRegistryStore } from './services/tag-registry.store';
import { ReviewerSession } from './services/reviewer-session.service';
import { CliCatalogStore } from './features/cli';
import type { TaskScreenshot } from './features/screenshots';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { MenuComponent, MenuItem, MenuItemClickEvent } from '@studio/ui/components/menu/index';
import { CostBreakdownService } from './features/tokens';
import { CostBreakdownDialogComponent } from './features/tokens/lazy';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { AuthService } from './services/auth.service';
import { AuthGateComponent } from './components/auth-gate/auth-gate';
import { CodexSignInDialogService, ClaudeSignInDialogService } from './features/remote-hosts';
import { CodexSignInDialogComponent, ClaudeSignInDialogComponent } from './features/remote-hosts/lazy';
import { ScrollMemoryDirective } from './directives/scroll-memory.directive';
import { ServerCheckoutBoardNoticeComponent } from './features/server-checkout';
const SHELL_PANES_FALLBACK: ShellPanesVisible = {
  prompt: false,
  protocol: false,
  git: false,
};
@Component({
  selector: 'app-root',
  imports: [
    DeliverySectionComponent, BoardGroupSwitcherComponent, ServerCheckoutBoardNoticeComponent,
    TaskColumnComponent,
    ScrollMemoryDirective,
    TaskDetailComponent,
    DetailLoadErrorComponent,
    TaskDetailLoadSectionsComponent,
    TaskMoveRefusalComponent,
    OrchestratorSideSheetHostComponent,
    OrchestratorFeedComponent,
    ProjectOverlaysComponent,
    AutoReviewIndicatorComponent,
    StatusBarComponent, StatusBarUsageHostComponent, AccountControlComponent,
    CreateTaskDialogComponent,
    DossierGroupBoardComponent,
    BoardDocumentFocusDirective,
    BoardDocumentSummaryComponent,
    ErrorDialogComponent,
    ConfirmDialogComponent,
    NotificationStackComponent,
    MediaLightboxComponent,
    OfflineBannerComponent,
    PublicDemoBannerComponent,
    RecoverySignInNoticeComponent,
    TerminalSignInConfirmComponent,
    ProjectTabsComponent,
    E2ECleanupDialogComponent,
    TagManagerDialogComponent,
    WorkspaceOverlaysHostComponent,
    WorkspaceBannerComponent,
    WorkspaceCreateDialogComponent, OnboardProjectDialogComponent,
    UpdateVersionBadgeComponent,
    UpdateCenterComponent,
    UpdateBlockModalComponent,
    VerboseDebugHostComponent,
    FiltersDropdownComponent,
    KanbanFilterSidesheetComponent, ActiveBoardFiltersComponent, TagFiltersComponent, TagChipsComponent,
    TooltipDirective,
    MenuComponent,
    StudioShellComponent, TaskDefaultsControlComponent,
    StudioTabActionsComponent,
    ProjectHubViewComponent,
    StudioDiffViewComponent,
    StudioActivityViewComponent,
    LoadingSurfaceComponent,
    CostBreakdownDialogComponent,
    ProjectUrlPreviewTabComponent,
    WorkbenchTabHostComponent,
    AuthGateComponent,
    CodexSignInDialogComponent,
    ClaudeSignInDialogComponent,
  ],
  // Cycle 7b: OnPush. The shell mounts kanban + detail panel + many
  // sheets; default (Default) change detection re-checked the whole
  // tree on every async event (every poll tick, every signal write).
  // OnPush means CD only runs when an @Input changes (signals already
  // mark themselves dirty), or an event handler in the template fires.
  // The board sub-tree was already covered indirectly by TaskCard's
  // OnPush; promoting the shell ensures the sibling sheets and the
  // header don't trigger whole-app passes during a 2 s grouped poll.
  changeDetection: ChangeDetectionStrategy.OnPush,
  // Keep styles global to this subtree — the App shell still owns the
  // .header*, .filter-chip*, .overlay*, .create-dialog*, .error-dialog*
  // class rules used by the extracted dialogs and project-tabs.
  encapsulation: ViewEncapsulation.None,
  templateUrl: './app.html',
  styleUrl: './app.scss',
})
export class App implements OnInit, OnDestroy {
  readonly shellAccess = inject(ShellAccessService);
  private readonly projectLookup = inject(ProjectLookupService);
  private readonly firstRunLaunch = inject(FirstRunLaunchService);
  private readonly gitHubApp = inject(GitHubAppService);
  readonly auth = inject(AuthService); private studioInitialized = false;
  /** ES-3: the Confirm terminal sign-in page, read from the hash before sign-in. */
  readonly terminalSignIn = inject(TerminalSignInRouteService);
  readonly jobService = inject(TaskService);
  private readonly reviewerSession = inject(ReviewerSession);
  readonly errorDialog = inject(ErrorDialogService);
  /** Drives the deferred confirm dialog mount; both dialogs stay out of the initial bundle. */
  readonly confirmDialog = inject(ConfirmDialogService);
  readonly devTools = inject(DevToolsService);
  readonly clientService = inject(ClientService);
  private readonly notifications = inject(NotificationService);
  readonly featureFlags = inject(FeatureFlagsService);
  readonly projectHubUrls = inject(ProjectHubUrlService);
  private readonly orchestratorFeedStore = inject(OrchestratorFeedStore);
  private readonly _completionSound = inject(TaskCompletionSoundService);
  readonly updateClient = inject(UpdateClientService);
  private readonly _magazineOwnerNotifications = inject(MagazineOwnerNotificationService);
  private readonly _updateBridge = inject(UpdateNotificationBridge);
  readonly studioTabState = inject(StudioTabStateService);
  readonly pageContext = inject(PageContextService);
  readonly routeDetailTab = signal<TaskDetailRouteTab | null>(null);
  readonly routeInspectorTab = signal<TaskInspectorRouteTab | null>(null);
  readonly studioRouteReady = signal(false);
  private pendingStudioTaskReference: string | null = null;
  readonly orchestratorComposerContext = computed(() => buildComposerLocationContext(
    this.studioTabState.activeTab(),
    this.jobService.jobs(),
  ));
  private readonly studioPanelState = inject(StudioPanelStateService);
  private readonly nowTick = inject(NowTickService).now;

  /** Task selection state lives in TaskSelectionService; handlers stay here. */
  private readonly jobSelection = inject(TaskSelectionService);
  private readonly lanePager = inject(LanePagerService);
  readonly selectedJob = this.jobSelection.selected;
  readonly detailPreview = this.jobSelection.detailPreview;
  readonly selectedCore = this.jobSelection.selectedCore;
  readonly detailResourceStates = this.jobSelection.resourceStates;
  readonly boardLoading = this.jobService.loading;
  readonly detailLoading = this.jobSelection.detailLoading;
  readonly detailLoadError = this.jobSelection.detailLoadError;
  readonly triageToast = this.jobSelection.triageToast;
  // ASS-1751: run-activity pill for the slim studio tab-bar header. The
  // studio shell hides <app-detail-header>, so the open task's run state is
  // surfaced here (the kanban side-panel keeps its own header pill).
  // AGT-2378: read through to the live board entry — the detail snapshot is
  // frozen at open time and would pin the pill on "kein aktiver Run". The live
  // entry only wins when it is at least as fresh, so a mutation just applied to
  // the open task does not flicker back — see `freshestRunInfo`.
  readonly studioRunActivityBadge = computed(() => {
    const detail = this.selectedJob();
    if (!detail) return null;
    const info = freshestRunInfo(detail.info, this.jobService.jobs());
    return buildRunActivityBadge(info, this.nowTick());
  });
  @ViewChild('jobDetail') private jobDetailRef?: TaskDetailComponent;
  private readonly jobDetailSig = viewChild<TaskDetailComponent>('jobDetail');
  readonly studioTriageActingId = computed(() => this.jobDetailSig()?.triageActingId() ?? null);
  readonly shellPanesVisible = computed<ShellPanesVisible>(
    () => this.jobDetailSig()?.panesVisible() ?? SHELL_PANES_FALLBACK,
  );
  private readonly orchestratorPanel = inject(OrchestratorPanelStateService);
  readonly orchestratorPanelOpen = this.orchestratorPanel.open;
  readonly costBreakdownOpen = inject(CostBreakdownService).open;
  readonly mediaLightboxOpen = inject(MediaLightboxService).active;
  readonly workspaceOverlaysOpen = inject(WorkspaceOverlaysService).anyOpen;
  readonly codexSignInRequest = inject(CodexSignInDialogService).request;
  readonly claudeSignInRequest = inject(ClaudeSignInDialogService).request;
  readonly chatProjectRequest = signal<{ projectName: string } | null>(null);
  onChatProjectRequestHandled(request: { projectName: string }): void {
    if (this.chatProjectRequest() === request) this.chatProjectRequest.set(null);
  }
  /** Records the lane the user was triaging in. When the open job's state
   *  diverges from this (e.g. an external client moved it) we treat that as
   *  an auto-advance and toast accordingly. */
  private triageLaneState: string | null = null;
  /**
   * Whether the studio active tab the active-tab→selection effect last saw
   * was a task. Lets that effect distinguish "user navigated away FROM a task
   * tab" (strip the stale task route, even if the detail fetch is still in flight)
   * from "cold boot landed on a non-task tab that carries a task deep link"
   * (leave it for `restoreFromUrl`). Without it, a fast task→board switch made
   * before the detail resolved would keep the stale param and let the late
   * fetch yank the user back onto the task — the very F5 symptom, mid-session.
   */
  private studioActiveTabWasTask = false;
  /**
   * Set for one selection-change tick when the user steps through the lane
   * via the pager / cursor keys (j/k/arrows/Prev/Next). The studio-shell
   * mirror effect consumes it to RETARGET the active task tab in place
   * rather than opening a fresh tab per step — so walking a lane reloads
   * the one tab instead of leaving a trail of them.
   */
  private laneNavRetarget = false;
  private relatedOpenToken = 0;
  /**
   * Read-only "Verbose Debug" overlay state opened from the orchestrator
   * side sheet's bug button. The protocol pane has its own copy that lives
   * inside the task chat workbench and reuses the live polling services;
   * this app-shell instance is the lazy-fetched escape hatch for the
   * project side sheet's "🐞" affordance, which is reachable even when the
   * task detail isn't currently displayed.
   */
  readonly verboseDebugContext = signal<VerboseDebugContext | null>(null);
  /**
   * Cycle 10a: create-job dialog state + open/cancel/submit logic
   * lives in CreateTaskFormService. The shell re-exposes the visibility
   * signal + the bound fields via getters so the existing template
   * bindings keep working unchanged.
   */
  readonly createJobForm = inject(CreateTaskFormService);
  /** Cycle 10b: board-mutation handlers (drag/drop, reorder, delete, archive, etc.) live here. */
  private readonly boardMutations = inject(BoardMutationsService);
  private readonly boardDrag = inject(BoardDragStateService);
  /** Re-exposed for the column template so the Archive-all button can disable
   *  itself + show a spinner while a bulk archive is in flight. */
  readonly archivingInProgress = this.boardMutations.archiving;
  /** Cycle 10c: triage panel + j/k navigation + auto-advance live here. */
  readonly triage = inject(TriageController);
  private readonly exclusiveMark = inject(ExclusiveMarkActions);
  private readonly acceptanceRefusals = inject(AcceptanceRefusalStore);
  private readonly acceptanceReadiness = inject(AcceptanceReadinessStore);
  readonly showCreate = this.createJobForm.visible;
  readonly availableModels = this.createJobForm.availableModels;
  /**
   * Cycle 9g: per-project overlay state (orch-feed / project-shell /
   * analysis-report) lives in ProjectOverlaysService.
   * The shell re-exposes the read signals so existing template guards +
   * keyboard guards work unchanged; the `<app-project-overlays />`
   * container owns the rendering.
   */
  readonly projectOverlays = inject(ProjectOverlaysService);
  readonly orchFeedProject = this.projectOverlays.orchFeedProject;
  readonly projectShellName = this.projectOverlays.projectShellName;
  readonly projectShellRail = this.projectOverlays.projectShellRail;
  readonly analysisReportFocus = this.projectOverlays.analysisReportFocus;
  /**
   * Cycle 9g: workspace overlay state (tokens / screenshots / cli-admin)
   * lives in WorkspaceOverlaysService. The shell re-exposes the read
   * signals so the existing template guards keep working unchanged; the
   * `<app-workspace-overlays />` container owns the actual rendering.
   */
  private readonly workspaceOverlays = inject(WorkspaceOverlaysService);
  /**
   * Owns the create-workspace modal visibility. Public so the template
   * can bind <code>workspaceManager.createOpen()</code> for the
   * <code>@if</code> guard around <code>&lt;app-workspace-create-dialog&gt;</code>;
   * the studio-shell calls into it via <code>openCreate()</code> when
   * the "+ Add workspace" affordance fires.
   */
  readonly workspaceManager = inject(WorkspaceManagerService);
  private readonly registryWatchPathRefresh = effect(() => {
    if (this.workspaceManager.registryChanged() === 0) return;
    untracked(() => this.loadWatchPaths());
  });
  readonly workspaceTokensOpen = this.workspaceOverlays.tokensOpen;
  readonly workspaceScreenshotsOpen = this.workspaceOverlays.screenshotsOpen;
  readonly cliAdminOpen = this.workspaceOverlays.cliAdminOpen;
  /**
   * Drives the status-bar Settings button's pressed/active state. Excludes
   * the 'caps' (CLI usage) section in both layouts: that section owns the
   * separate "Usage" pill, and letting Settings light up for it too would
   * put the single `--studio-accent` active fill on two rail items at once
   * (see WorkspaceOverlaysService.anyOpenExceptUsage).
   */
  readonly workspaceSettingsOpen = computed(() => this.featureFlags.vsCodeLayout()
    ? this.studioTabState.activeTab()?.kind === 'workspace-settings'
      && this.workspaceOverlays.section() !== 'caps'
    : this.workspaceOverlays.anyOpenExceptUsage());
  private hashListener: (() => void) | null = null;
  private kanbanKeyListener: ((ev: KeyboardEvent) => void) | null = null;
  readonly watchPaths = signal<WatchPathEntry[]>([]);
  readonly watchPathsLoaded = signal(false);
  /**
   * Cycle 9 / ADR-0034: search query, four faceted filters, URL hash +
   * query-param round-trip, and `filteredGrouped` derivation all live
   * in BoardFiltersService (features/board/state/board-filters.service.ts).
   * The shell re-exposes the same signal/computed/method names so
   * existing template bindings keep working unchanged.
   */
  private readonly boardFilters = inject(BoardFiltersService);
  private readonly tagRegistryStore = inject(TagRegistryStore);
  private readonly cliCatalogStore = inject(CliCatalogStore);
  readonly activeProjects = this.boardFilters.activeProjects;
  /** Active project names as a plain readonly array for the workspace banner input. */
  readonly bannerProjects = this.boardFilters.bannerProjects;
  // Cycle 9: side-sheet width owned by UiPreferencesService.
  private readonly uiPrefs = inject(UiPreferencesService);
  readonly sideSheetWidth = this.uiPrefs.sideSheetWidth;
  readonly collapsedGroups = signal<Set<string>>(
    new Set(JSON.parse(localStorage.getItem('collapsedGroups') ?? '[]')),
  );
  /**
   * Per-lane collapse preference for the main board. Values are state ids
   * (`1-preparation` … `7-archive`); a state present here renders as a
   * narrow rail instead of a full column. Persisted in localStorage so the
   * user's layout survives reloads. Default is empty (everything expanded)
   * to keep the first-run board useful before any customisation.
   */
  /**
   * Cycle 9 / ADR-0034: lane collapse and container focus state live in
   * LaneCollapseService (features/board/state/lane-collapse.service.ts).
   * The shell exposes the same `collapsedLanes` and `focusedContainer`
   * signal references so existing template bindings and computeds keep
   * working unchanged. Methods further down delegate to the service.
   */
  private readonly laneCollapse = inject(LaneCollapseService);
  // Initialize document theme before the auth gate can render.
  readonly theme = inject(ThemeService).theme;
  readonly collapsedLanes = this.laneCollapse.collapsedLanes;
  readonly focusedContainer = this.laneCollapse.focusedContainer;
  readonly taskNavCollapsed = this.uiPrefs.taskNavCollapsed;

  /**
   * Board "Group by Dossier" toggle. When on, the board case renders the
   * Dossier groups instead of the lane columns. The groups use the same
   * `displayGrouped` feed (via `dossierBoardTasks`) so search + filters apply to
   * both shapes identically. Persisted in UiPreferencesService.
   */
  readonly groupByDossier = this.uiPrefs.groupByDossier;
  toggleGroupByDossier(): void {
    this.uiPrefs.toggleGroupByDossier();
  }
  /**
   * Flat, de-duplicated task list for the Dossier groups. Sourced from the visible
   * lane feed so the Dossier view honours the active search + filters;
   * `flattenGrouped` collapses the `review`/`autoReview` legacy alias so no card
   * is counted twice.
   */
  readonly dossierBoardTasks = computed(() => flattenGrouped(this.displayGrouped()));

  /**
   * Card density was abolished (AGT-2035): job cards always render full. This
   * stays as a constant `false` so the remaining `[compact]` bindings resolve
   * to full rendering without threading the removed preference everywhere.
   */
  readonly effectiveCompactCards = computed<boolean>(() => false);
  readonly showE2ECleanup = signal(false);
  readonly showTagManager = signal(false);
  readonly devToolsMenuOpen = signal(false);
  /**
   * Free-text query for the kanban search box. Matched as a case-insensitive
   * substring across every TaskInfo field that's loaded for the grouped view
   * (title, id, project, agent, model, CLI, session, state, owner, phase,
   * type, tag ids). Prompt-body text is intentionally not searched here -
   * grouped jobs don't carry their prompts, so a "matches body" pretence
   * would lie. Ephemeral; not persisted to localStorage.
   */
  // Cycle 9 / ADR-0034: filter state + URL sync delegated to BoardFiltersService.
  readonly searchQuery = this.boardFilters.searchQuery;
  readonly filterBadgeCount = computed(() => this.boardFilters.activeFilterCount());
  readonly hasActiveFiltersOrSearch = this.boardFilters.hasActiveFiltersOrSearch;
  readonly filteredGrouped = this.boardFilters.filteredGrouped;
  readonly filteredTaskCount = this.boardFilters.filteredTaskCount;
  readonly totalTaskCount = this.boardFilters.totalTaskCount;

  onSidesheetClearAll(): void {
    this.boardFilters.clearSearchAndFilters();
  }

  /**
   * F25: opens the activity-bar Filters panel and focuses the search
   * input inside the inline filter UI. Bound to the `/` keyboard
   * shortcut, which previously toggled the right-edge filter sheet
   * before the sheet was collapsed into a single source-of-truth
   * activity-bar panel.
   */
  private openFiltersPanelAndFocusSearch(): void {
    if (this.studioPanelState.active() !== 'filters' || !this.studioPanelState.visible()) {
      this.studioPanelState.toggle('filters');
      if (!this.studioPanelState.visible()) {
        this.studioPanelState.setVisible(true);
      }
    }
    queueMicrotask(() => {
      const input = document.querySelector<HTMLInputElement>(
        '[data-testid="kanban-filter-sidesheet-search"]',
      );
      input?.focus();
      input?.select();
    });
  }

  readonly projectNames = computed(() => {
    return !this.shellAccess.operator()
      ? this.projectLookup.allProjects().map(project => project.displayName)
      : this.watchPaths().map((wp) => wp.name);
  });
  readonly noProjectAccess = computed(() => {
    const status = this.auth.status();
    return status?.profile === 'networked' && status.authenticated && status.user?.role !== 'owner'
      && (status.user?.projects.length === 0 || (this.watchPathsLoaded() && this.projectNames().length === 0));
  });

  // Cycle 9 / ADR-0034: filter signals + URL sync delegated to BoardFiltersService.
  // The shell re-exposes the same names so existing template bindings + call
  // sites keep working unchanged.
  readonly activeClientFilter = this.boardFilters.activeClientFilter;
  readonly activeTypeFilter = this.boardFilters.activeTypeFilter;
  readonly activeTagFilter = this.boardFilters.activeTagFilter;
  readonly activeType = this.boardFilters.activeType;
  readonly hasActiveFilters = this.boardFilters.hasActiveFilters;
  /** Workspace tag registry, refreshed on init via `loadTagRegistry`. */
  readonly tagRegistry = this.tagRegistryStore.tags;
  readonly tagRegistryById = this.tagRegistryStore.byId;

  /** Static option list for the type filter dropdown. */
  readonly typeFilterOptions: readonly TypeFilterOption[] = [
    { value: 'bug', label: 'Bugs', icon: '🐞', kind: 'bug' },
    { value: 'feature', label: 'Features', icon: '✨', kind: 'feature' },
    { value: 'chore', label: 'Chores', icon: '·', kind: 'chore' },
  ];

  setClientFilter(id: string | null): void {
    this.boardFilters.setClientFilter(id);
  }
  clientFilterChange(event: Event): string | null {
    return this.boardFilters.clientFilterChange(event);
  }
  clearTypeFilters(): void {
    this.boardFilters.clearTypeFilters();
  }
  onSetType(type: string | null): void {
    this.boardFilters.onSetType(type);
  }
  toggleTypeFilter(type: string): void {
    this.boardFilters.toggleTypeFilter(type);
  }
  toggleTagFilter(id: string): void {
    this.boardFilters.toggleTagFilter(id);
  }
  loadTagRegistry(): void {
    this.jobService.listTags().subscribe({
      next: (tags) => this.tagRegistryStore.set(tags),
      error: () => this.tagRegistryStore.set([]),
    });
  }

  // The visible lane order is the canonical Order field, which is also what
  // ProjectRunner.GetNextReadyJob picks by. Keeping a single source of truth
  // here means "what's at the top of Ready runs first" is structurally true,
  // not just usually true.
  readonly displayGrouped = this.filteredGrouped;

  /**
   * AGT-2819: the lane ordering rules live in `buildFocusLanes` /
   * `buildLaneGroups` (features/board). The shell only feeds them the filtered
   * board state.
   */
  readonly focusGroups = computed<BoardLane[]>(() => buildFocusLanes(this.displayGrouped()));

  readonly laneGroups = computed<BoardLaneGroup[]>(
    () => buildLaneGroups(this.displayGrouped(), this.boardDrag.active()),
  );

  /**
   * AGT-3590: below tablet width the studio board shows one container at a
   * time, picked in the group switcher. `studioBoardFocus` is the container
   * shown alone (null: all of them); on wide boards it is the container focus.
   */
  readonly singleGroupBoard = this.laneCollapse.singleGroupLayout;
  readonly singleLaneBoard = this.laneCollapse.singleLaneLayout;
  readonly mobileLaneChoice = signal<string | null>(null);
  readonly mobileLaneOptions = computed(() => [
    ...this.laneGroups().flatMap(group => group.lanes.map(lane => ({
      id: lane.state, label: lane.title, groupId: group.id,
    }))),
    ...(this.visibleDeliveryGroup()?.columns.map(column => ({
      id: `delivery:${column.id}`, label: column.title, groupId: DELIVERY_GROUP_ID,
    })) ?? []),
  ]);
  readonly mobileLane = computed(() => {
    const options = this.mobileLaneOptions();
    return options.find(option => option.id === this.mobileLaneChoice()) ?? options[0] ?? { id: '', label: '', groupId: '' };
  });
  selectMobileLane(id: string): void {
    this.mobileLaneChoice.set(id);
  }
  readonly deliveryGroupId = DELIVERY_GROUP_ID;
  private readonly deliverySection = viewChild<DeliverySectionComponent>('deliverySection');
  readonly visibleDeliveryGroup = computed(() => {
    const section = this.deliverySection();
    return section?.visible() ? section.group() : null;
  });
  readonly studioBoardFocus = computed(() => this.singleLaneBoard()
    ? this.mobileLane()?.groupId ?? null
    : this.laneCollapse.boardFocus([
      ...this.laneGroups().map((g) => g.id),
      ...(this.visibleDeliveryGroup() ? [DELIVERY_GROUP_ID] : []),
    ]));
  selectBoardGroup(id: string): void {
    this.laneCollapse.selectSingleGroup(id);
  }
  // Copilot removed: no CLI exposes the inline path/token config card, so the
  // error-dialog "Open CLI config" affordance is permanently disabled.
  readonly selectedJobUsesCopilot = computed(() => false);

  // Cycle 9j: triageLanePeers lives in TaskSelectionService.
  readonly triageLanePeers = this.jobSelection.triageLanePeers;

  /** Position (1-based) + total used by the slim-tab pager next to the
   *  prev/next arrows. Reads the lane-pager SNAPSHOT (not the live lane
   *  peers) so the count stays stable when the open task is moved to a
   *  different lane via the overflow menu (ASS-661 req 4): the snapshot's
   *  lane is fixed at capture, and `advanceAfterMutation` drops the moved
   *  task + advances within that same lane, so the pager never jumps to
   *  the destination lane's count. 0 (rendered "—") when the open task has
   *  left the captured iteration. */
  readonly slimPagerPosition = computed<number>(() => {
    const snap = this.lanePager.snapshot();
    const job = this.selectedJob();
    if (!snap || !job) return 0;
    const idx = snap.jobs.findIndex((j) => j.taskKey === job.info.taskKey);
    return idx >= 0 ? idx + 1 : 0;
  });
  readonly slimPagerTotal = computed<number>(() => this.lanePager.total());

  /** Lane the pager iterates (snapshot lane, fallback to the open job's
   *  state). Drives the slim header's navigation-only lane dropdown — it
   *  shows which lane Prev/Next pages through, not the open job's live
   *  state (the two diverge after an external lane change). */
  readonly studioPagerLaneState = computed<string>(
    () => this.lanePager.snapshot()?.lane ?? this.selectedJob()?.info.state ?? '',
  );

  /**
   * Lane options for the slim studio header's lane dropdown. The studio
   * shell hides the projected <app-detail-header> (which owns the kanban
   * detail's own lane select), so this surfaces the navigation-only lane
   * picker in the tab-bar header the user actually sees. Order/labels mirror
   * DetailHeaderComponent.laneOptions: the orchestrator-controlled lanes
   * (3-progress, 4-auto-review) are omitted — they are not manual navigation
   * targets, matching the context menu that refuses them as move targets.
   */
  readonly studioLaneOptions: readonly { state: string; label: string }[] = [
    TaskState.Preparation,
    TaskState.Ready,
    TaskState.Escalated,
    TaskState.HumanReview,
    TaskState.Completed,
    TaskState.Archive,
  ].map((state) => ({ state, label: laneName(state) }));

  /**
   * Slim-header lane dropdown change → navigation only (ASS-661). Re-points
   * the pager at the chosen lane and opens a task in it; the current task is
   * never moved (lane moves live in the overflow context menu). Re-syncs the
   * native control to the real pager lane afterward: `navigateToLane`
   * captures the snapshot synchronously, so by the microtask the lane signal
   * reflects the landed lane; when navigation is declined (empty lane) it
   * stays put, snapping the <select> back off the user's transient pick.
   */
  onStudioLaneChange(event: Event): void {
    const info = this.selectedJob()?.info;
    if (!info) return;
    const target = event.target as HTMLSelectElement;
    const next = target.value;
    const current = this.studioPagerLaneState() || info.state;
    queueMicrotask(() => { target.value = this.studioPagerLaneState() || info.state; });
    if (!next || next === current) return;
    this.jobSelection.navigateToLane(next);
  }

  // Cycle 10a: form state (newTitle/newPrompt/newCliType/etc.) lives in
  // CreateTaskFormService. Pass-through getters keep the existing
  // template `[(ngModel)]` and helper-method bindings working unchanged.
  readonly cliTypes = CLI_TYPES;

  cliTypeLabel(t: CliType): string {
    return fmtCliTypeLabel(t);
  }
  formatMultiplier(mult: number | null): string {
    return fmtMultiplier(mult);
  }
  onCreateCliTypeChange(t: CliType): void {
    this.createJobForm.onCreateCliTypeChange(t);
  }
  onDefaultCliChange(t: CliType): void {
    void t;
    this.createJobForm.applyStoredCliDefault();
  }
  onDefaultModelChange(ev: { cliType: CliType; model: string; thinkingLevel: string | null }): void {
    this.createJobForm.onDefaultModelChange(ev);
  }
  canAddTaskToGroup(state: string): boolean {
    return this.createJobForm.canAddTaskToGroup(state);
  }

  readonly devToolsFlags = computed(() => this.devTools.flags());

  readonly devtoolsMenuItems = computed<readonly MenuItem[]>(
    () => buildDevtoolsMenuItems(this.devToolsFlags()),
  );

  onDevtoolsMenuItemClick(ev: MenuItemClickEvent): void {
    switch (ev.id) {
      case DEVTOOLS_MENU_IDS.orchestratorConfig:
        this.onPickOrchestratorConfig();
        break;
      case DEVTOOLS_MENU_IDS.tagManager:
        this.onPickTagManager();
        break;
      case DEVTOOLS_MENU_IDS.updateStable:
        this.onPickUpdateStable();
        break;
      case DEVTOOLS_MENU_IDS.deleteE2E:
        this.onPickDeleteE2E();
        break;
    }
  }

  onPickUpdateStable(): void {
    this.devToolsMenuOpen.set(false);
    this.updateClient.openCenter();
    void this.updateClient.refreshNow();
  }

  /**
   * Slim detail-header proxies — the studio tab-bar surfaces a few
   * task-tab actions that live on the embedded TaskDetailComponent.
   * Forward the click through the ViewChild so the action runs on the
   * same component instance the user is looking at.
   */
  onShellTogglePane(pane: 'prompt' | 'protocol' | 'git'): void {
    this.jobDetailRef?.togglePane(pane);
  }

  onPickDeleteE2E(): void {
    this.devToolsMenuOpen.set(false);
    this.showE2ECleanup.set(true);
  }

  onPickTagManager(): void {
    this.devToolsMenuOpen.set(false);
    this.showTagManager.set(true);
  }

  onTagManagerClosed(): void {
    this.showTagManager.set(false);
    // Pick up any out-of-band changes (e.g. a deletion that was reported
    // back as a banner after the dialog had already started rendering)
    // by refreshing the store from the server.
    this.loadTagRegistry();
  }

  onPickOrchestratorConfig(): void {
    this.devToolsMenuOpen.set(false);
    this.openOrchestratorSettings();
  }

  /**
   * AGT-1812: the standalone Orchestrator-settings modal was retired. The header
   * Dev-tools "Orchestrator config" entry and the orchestrator side-sheet gear
   * now open the platform-global lifecycle flags as the "Orchestrator" section of
   * the one consolidated Settings view (Global group).
   */
  openOrchestratorSettings(): void {
    if (this.featureFlags.vsCodeLayout()) {
      this.openWorkspaceSettingsInStudio('orchestrator');
      return;
    }
    this.workspaceOverlays.openOrchestrator();
  }

  /**
   * F2: id of a job that was just created via the +Add dialog. Lane
   * cards binding this signal render a brief highlight pulse + scroll
   * themselves into view so a new task isn't lost on a 200+ card board.
   * Cleared automatically after one animation cycle.
   */
  readonly justCreatedJobId = signal<string | null>(null);
  private readonly destroyRef = inject(DestroyRef);
  private detailPrefetchScheduled = false;

  constructor() {
    // The deferred detail view can download after the board has painted. Keep
    // its first-use network work out of the board's critical rendering path.
    afterEveryRender(() => {
      if (this.detailPrefetchScheduled || !document.querySelector('[data-testid="task-card"]')) return;
      this.detailPrefetchScheduled = true;
      requestAnimationFrame(() => requestAnimationFrame(() => {
        if (this.destroyRef.destroyed) return;
        const preload = () => {
          if (!this.destroyRef.destroyed) void import('./features/task-detail/task-detail');
        };
        if ('requestIdleCallback' in window) window.requestIdleCallback(preload, { timeout: 1000 });
        else setTimeout(preload, 0);
      }));
    });
    // F12: the open Human Review card ranks its gaps by its readiness answer.
    effect(() => {
      const info = this.selectedJob()?.info;
      if (info?.state === TaskState.HumanReview) untracked(() => void this.acceptanceReadiness.ensure(info));
    });
    effect(() => {
      if (this.shellAccess.operator() || !this.projectLookup.loaded()) return;
      this.watchPaths.set(this.projectLookup.allProjects().map(project => ({
        name: project.displayName,
        path: project.storageLocation,
        rootPath: project.rootPath ?? project.storageLocation,
      })));
    });
    effect(() => {
      const allowed = this.auth.studioAllowed();
      const statusKnown = this.auth.status() !== null;
      if (allowed && !this.studioInitialized) untracked(() => this.initializeStudio());
      else if (statusKnown && !allowed && this.studioInitialized) untracked(() => this.teardownStudio());
    });
    effect(() => {
      if (this.projectHubUrls.appliedRevision() === 0) return;
      // Project Hub resolves the stable-ID Document routes as well as hub pages.
      const route = parseStudioRoute(window.location.hash);
      if (route?.kind !== 'hub' && route?.kind !== 'workbench' && route?.kind !== 'workbenches') return;
      untracked(() => this.studioRouteReady.set(true));
    });

    effect(() => {
      if (!this.projectLookup.loaded() || this.studioRouteReady()) return;
      const kind = parseStudioRoute(window.location.hash)?.kind;
      if (kind === 'graph' || kind === 'workbench' || kind === 'workbenches')
        untracked(() => this.syncStudioRouteFromHash());
    });

    // Cycle 10a: refresh the kanban after a successful create — the
    // CreateTaskFormService doesn't call jobService.refresh itself
    // because that orchestration concern lives here. F2: also flag the
    // new card so it pulses + scrolls into view, and surface a toast
    // with the title that the operator just submitted.
    this.createJobForm.submitted$.subscribe(({ jobId, watchPath, title }) => {
      this.refresh();
      this.justCreatedJobId.set(jobId);
      const toastId = this.notifications.notify({
        kind: 'info', message: `Created "${title}"`,
        actions: [{ label: 'Open card', callback: () => {
          this.notifications.dismiss(toastId);
          this.onOpenTaskFromSession({ jobId, watchPath });
        } }],
      });
      setTimeout(() => this.notifications.dismiss(toastId), 8000);
      setTimeout(() => {
        if (this.justCreatedJobId() === jobId) this.justCreatedJobId.set(null);
      }, 2500);
    });

    this.pageContext.createTaskRequests$.subscribe(request => {
      this.createJobForm.openPageTask(request, this.watchPaths());
    });
    this.pageContext.openChatRequests$.subscribe(context => {
      // Each click is a new command, including a second click for the same
      // project after the operator has changed the chat scope in the sheet.
      this.chatProjectRequest.set({ projectName: context.projectName });
      this.orchestratorPanel.setOpen(true);
    });

    // Cycle 10c: bridge TriageController to the TaskDetailComponent's
    // "acting" highlight via a closure so the ViewChild can resolve
    // lazily at call time. The closure is fine to register here because
    // it doesn't dereference jobDetailRef until invoked.
    this.triage.setClearActingCallback(() => this.jobDetailRef?.clearTriageActing());

    // Studio-shell mirror: keep BoardFiltersService.activeProjects in
    // lock-step with the project the active tab is contextually "in" —
    // for EVERY project-bound tab kind, not just boards. Without this the
    // filter/count surfaces (filteredTaskCount, the filter panel, the
    // projected lanes) kept the previous scope when the user opened a
    // Deck / Backlog / Task tab, leaking foreign-project elements
    // and an all-projects total (e.g. "193") while the breadcrumb named
    // the selected project. setSoleProject is idempotent so repeated tab
    // activations don't toggle the filter off.
    effect(() => {
      if (!this.featureFlags.vsCodeLayout()) return;
      const tab = this.studioTabState.activeTab();
      if (!tab) return;
      // `null`  → workspace-wide ("All projects"): clear the project filter.
      // string  → narrow to exactly that project.
      // `undefined` → context unknown (diff/welcome, or a task whose job
      //               hasn't loaded yet): leave the current scope untouched.
      let project: string | null | undefined;
      switch (tab.kind) {
        case 'board':
          project = tab.projectName === '__all__' ? null : tab.projectName;
          break;
        case 'feed':
          project = null;
          break;
        case 'graph':
        case 'workbenches':
        case 'workbench':
        case 'hub':
          project = tab.projectName;
          break;
        case 'task':
          // AGT-2692: the scope stamped when the tab was opened wins over the
          // task's own project, so opening a card from the All-projects board
          // keeps the app workspace-wide instead of switching projects.
          project = taskTabProjectScope(tab, key => this.taskProjectName(key));
          break;
        case 'activity':
          project = this.taskProjectName(tab.taskKey);
          break;
        default:
          project = undefined;
      }
      if (project === undefined) return;
      untracked(() => {
        if (project === null) {
          if (!this.boardFilters.hasExplicitProjectFilter()) this.boardFilters.clearProjectScope();
        } else {
          this.boardFilters.setSoleProject(project);
        }
      });
    });

    // Studio-shell mirror: when a job is selected through any path (URL
    // restore, board click, triage advance) and the new shell is on,
    // mirror it as a studio task tab so the editor area can project
    // <app-job-detail> via the task case. Without this the URL-restore
    // path would set selectedJob() but the new shell would show no tab.
    effect(() => {
      const selected = this.selectedJob();
      const visible = selected?.info ?? (this.selectedCore() ? this.detailPreview() : null);
      // A core-first step keeps the retarget hint until its first visible task.
      const retargetNav = !!visible && (this.laneNavRetarget || this.jobSelection.consumeTaskTabReplacement(visible.taskKey));
      if (visible) this.laneNavRetarget = false;
      if (!this.featureFlags.vsCodeLayout()) return;
      if (!visible) return;
      untracked(() => {
        this.mirrorSelectionToStudioTab(visible, retargetNav);
        if (this.pendingStudioTaskReference) {
          const publicReference = visible.key?.trim() || visible.displayKey?.trim() || visible.id;
          if (publicReference.toLowerCase() === this.pendingStudioTaskReference.toLowerCase()) {
            this.pendingStudioTaskReference = null;
            this.studioRouteReady.set(true);
          }
        }
      });
    });

    // Browser Back from a key-based task URL to a non-task URL must move the
    // editor shell with it. Selection alone is not tracked by the active-tab
    // effect below, so consume the explicit history event from the routing
    // service and focus the workspace board instead of leaving an empty task
    // tab active under a board URL.
    effect(() => {
      const revision = this.jobSelection.browserRouteCleared();
      if (revision === 0 || !this.featureFlags.vsCodeLayout()) return;
      untracked(() => {
        const tab = this.studioTabState.activeTab();
        if (tab?.kind === 'task') {
          this.studioTabState.activateAllProjectsBoard();
        }
      });
    });

    // Studio-shell active-tab → selection sync (F5/reload fix). Makes the
    // active studio tab the single source of truth for `selectedJob()` and
    // the canonical `#/tasks/<key>` route, so a reload restores the *current* view:
    //
    //   - Active tab is a task  → ensure `selectedJob` holds that task
    //     (re-hydrating from the persisted tab on a cold reload, so the
    //     task case paints its detail instead of "No task selected"; and
    //     covering in-session selectTab() which only flips the active key).
    //   - Active tab is NOT a task (board / project / hub / diff / activity)
    //     → drop any lingering selection and strip stale task route params.
    //     Without this, switching task→board leaves the task route in the URL and
    //     the next F5 re-opens the task detail instead of the board.
    //
    // Only `activeTab()` is tracked; `selectedJob()` is read untracked so
    // the effect reacts to tab changes (not to the selection updates it and
    // the mirror effect above make), avoiding a feedback loop.
    //
    // The non-task branch strips task route params when we either still hold a selection
    // OR just came from a task tab (`studioActiveTabWasTask`). The latter
    // catches a task→board switch made before the detail fetch resolved:
    // without it the stale param would survive and the in-flight fetch would
    // re-select the task (mid-session replay of the F5 bug). A cold boot that
    // lands on a non-task tab carrying a task deep link is *not* "coming
    // from a task", so the param is preserved for `restoreFromUrl`.
    effect(() => {
      if (!this.featureFlags.vsCodeLayout()) return;
      // A cold shared route resolves asynchronously. Until that route has
      // opened its target tab, the persisted/default active tab is stale
      // hydration input and must not clear the selection that just resolved.
      // The route-in mirror below opens the task tab and releases this gate.
      if (!this.studioRouteReady()) return;
      const tab = this.studioTabState.activeTab();
      untracked(() => {
        const selected = this.selectedJob();
        if (tab?.kind === 'task') {
          this.studioActiveTabWasTask = true;
          if (selected?.info.taskKey === tab.taskKey || this.detailPreview()?.taskKey === tab.taskKey) return;
          this.jobSelection.openDetailByTaskKey(tab.taskKey);
        } else {
          const cameFromTask = this.studioActiveTabWasTask;
          this.studioActiveTabWasTask = false;
          if (selected || cameFromTask) {
            this.jobSelection.clearSelectionForTabSwitch();
          }
        }
      });
    });

    effect(() => {
      if (!this.featureFlags.vsCodeLayout() || !this.studioRouteReady()) return;
      const tab = this.studioTabState.activeTab();
      if (!tab) return;
      // Project Hub routes are owned by ProjectHubUrlService because their
      // canonical identity is the immutable registry id, not a display slug.
      if (tab.kind === 'hub') return;
      let publicTaskReference: string | null = null;
      if (tab.kind === 'task') {
        const selected = this.selectedJob();
        if (selected) publicTaskReference = selected.info.key?.trim() || selected.info.displayKey?.trim() || selected.info.id;
      }
      const graphProjectId = tab.kind === 'graph' && tab.projectName
        ? this.projectLookup.getProjectDisplay(tab.projectName).id : null;
      const route = studioRouteForTab(tab, publicTaskReference, graphProjectId);
      if (!route) return;
      const detailTab = this.routeDetailTab() ?? 'overview';
      const selected = this.selectedJob();
      const inspectorTab = this.routeInspectorTab()
        ?? (selected?.info.state === TaskState.Progress ? 'activity' : 'protocol');
      untracked(() => {
        navigateStudioRoute(route);
        if (tab.kind === 'task') replaceTaskViewRoute(detailTab, inspectorTab);
      });
    });

    // Studio Workspace Settings render as an editor tab. Keep the existing
    // WorkspaceOverlaysService as the section/hash state holder, but close
    // that state when the settings tab is no longer the active surface.
    effect(() => {
      if (!this.featureFlags.vsCodeLayout() || !this.studioRouteReady()) return;
      const tab = this.studioTabState.activeTab();
      const open = this.workspaceOverlays.settingsOpen();
      untracked(() => {
        if (tab?.kind === 'workspace-settings') {
          if (!open) this.workspaceOverlays.open(this.workspaceOverlays.section());
        } else if (open) {
          this.workspaceOverlays.close();
        }
      });
    });

    effect(() => {
      const selected = this.selectedJob();
      const jobs = this.jobService.jobs();

      if (!selected) {
        return;
      }

      const latest = jobs.find((job) => job.taskKey === selected.info.taskKey);
      if (!latest) {
        return;
      }

      const currentExecution = selected.info.execution;
      const latestExecution = latest.execution;
      const executionChanged =
        (currentExecution?.status ?? null) !== (latestExecution?.status ?? null) ||
        (currentExecution?.runOutcome ?? null) !== (latestExecution?.runOutcome ?? null) ||
        (currentExecution?.processId ?? null) !== (latestExecution?.processId ?? null) ||
        (currentExecution?.exitCode ?? null) !== (latestExecution?.exitCode ?? null) ||
        (currentExecution?.durationSeconds ?? null) !== (latestExecution?.durationSeconds ?? null);

      if (selected.info.state === latest.state && !executionChanged) {
        return;
      }

      untracked(() => {
        // Token-guard the re-fetch: if the user (or an auto-advance after a
        // mutation) navigates to a different job while this request is in
        // flight, dropping the late response prevents the panel from
        // snapping back to the prior slug. Without this, a state-change
        // from the detail dropdown races advanceAfterMutation - the shell
        // re-fetches the just-moved job at the same time the pager wants
        // to land on the next slug, and whichever response arrives last
        // wins the `selectedJob` signal.
        const token = this.jobSelection.bumpOpenDetailToken();
        this.jobService.getDetail(latest.id, latest.watchPath).subscribe({
          next: (detail) => this.jobSelection.setSelectedFromAdvance(detail, token),
        });
      });
    });

    // External lane change: when the open job's state diverges from
    // `triageLaneState` and we did NOT initiate the move (no actingId
    // in flight), keep the user on this job but shrink the pager
    // snapshot so Prev/Next navigate the remaining peers.
    effect(() => {
      const sel = this.selectedJob();
      const lane = this.jobSelection.triageLaneState;
      if (!sel || !lane) return;
      if (this.jobSelection.consumeBrowserHistorySelection(sel.info.taskKey, sel.info.state)) return;
      if (sel.info.state === lane) return;
      if (this.jobDetailRef?.triageActingId() != null) return;
      untracked(() =>
        this.triage.handleExternalLaneChange(lane, sel.info.taskKey),
      );
    });

  }
  ngOnInit() { this.auth.initialize(); }
  private initializeStudio(): void {
    if (this.studioInitialized) return; this.studioInitialized = true;
    if (this.shellAccess.operator()) this.orchestratorFeedStore.start();
    // Backlog-lane spec: hydrate the filter bar from the URL hash before
    // rendering so a bookmark or copy-paste lands on the same view.
    this.boardFilters.hydrateFromUrl();
    if (this.shellAccess.operator()) this.loadTagRegistry();
    // ADR-0046: pre-fetch every CLI's model catalog at boot so the
    // chat-model badge, status-bar picker, and create dialog can render
    // their model lists synchronously instead of paying a round-trip on
    // first open.
    if (this.shellAccess.operator()) this.cliCatalogStore.hydrateAll();
    // 1-Hz wall-clock tick for the lane status RUNNING pill's elapsed
    // string. Light enough to leave running without gating - the only
    // consumer is the lane column's statusCluster computed.
    this.nowMsTickHandle = setInterval(() => this.nowMs.set(Date.now()), 1000);
    this.refresh();
    this.jobService.startLiveUpdates();
    this.projectHubUrls.start();
    if (this.shellAccess.operator()) {
      this.loadWatchPaths(false);
      this.jobService.refreshRunnerStatus();
      this.devTools.loadFlags();
      this.clientService.refresh();
    }
    this.jobSelection.restoreFromUrl();

    // Reconcile settings deep links with editor tabs.
    const applyHash = (event?: Event) => {
      const fromHistory = event?.type === 'popstate' || event?.type === 'hashchange';
      this.workspaceOverlays.syncFromHash();
      if (this.featureFlags.vsCodeLayout() && this.workspaceOverlays.settingsOpen()) {
        this.studioTabState.open({ kind: 'workspace-settings' });
      }
      const studioHandled = this.syncStudioRouteFromHash(fromHistory);
      if (!studioHandled) this.applyProjectShellHash(fromHistory);
    };
    // GitHub returns to a real path; move on to the settings route it belongs to.
    this.gitHubApp.captureReturn(window.location, window.history);
    applyHash();
    this.firstRunLaunch.maybeOpen(() => this.openWorkspaceSettingsInStudio('first-run'));
    this.hashListener = applyHash;
    window.addEventListener('hashchange', this.hashListener);
    window.addEventListener('popstate', this.hashListener);

    // Keyboard shortcuts for kanban container focus-expand: 1/2/3 focus
    // the corresponding container, 0 exits focus. Suppressed while the
    // user is typing in an input/textarea/contenteditable and while a
    // detail/overlay is open (the kanban isn't visible then).
    this.kanbanKeyListener = (ev: KeyboardEvent) => {
      if (ev.defaultPrevented || ev.metaKey || ev.ctrlKey || ev.altKey) return;
      if (this.selectedJob() !== null) return;
      if (this.showCreate()) return;
      if (this.workspaceOverlays.settingsOpen()) return;
      if (this.projectShellName() !== null) return;
      const target = ev.target as HTMLElement | null;
      if (target) {
        const tag = target.tagName;
        if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return;
        if ((target as HTMLElement).isContentEditable) return;
      }
      const ids = this.laneGroups().map((g) => g.id);
      if (ev.key === '1' && ids[0]) {
        this.toggleContainerFocus(ids[0]);
        ev.preventDefault();
        return;
      }
      if (ev.key === '2' && ids[1]) {
        this.toggleContainerFocus(ids[1]);
        ev.preventDefault();
        return;
      }
      if (ev.key === '3' && ids[2]) {
        this.toggleContainerFocus(ids[2]);
        ev.preventDefault();
        return;
      }
      if (ev.key === '0') {
        this.clearContainerFocus();
        ev.preventDefault();
        return;
      }
      // F25: `/` opens the activity-bar Filters panel and focuses its
      // search input. Replaces the previous binding that toggled the
      // right-edge filter sidesheet.
      if (ev.key === '/' && this.featureFlags.vsCodeLayout()) {
        this.openFiltersPanelAndFocusSearch();
        ev.preventDefault();
        return;
      }
    };
    window.addEventListener('keydown', this.kanbanKeyListener);

  }

  private teardownStudio(): void {
    this.jobService.stopLiveUpdates();
    this.orchestratorFeedStore.stop();
    if (this.hashListener) {
      window.removeEventListener('hashchange', this.hashListener);
      window.removeEventListener('popstate', this.hashListener);
      this.hashListener = null;
    }
    if (this.kanbanKeyListener) {
      window.removeEventListener('keydown', this.kanbanKeyListener);
      this.kanbanKeyListener = null;
    }
    if (this.nowMsTickHandle !== null) {
      clearInterval(this.nowMsTickHandle);
      this.nowMsTickHandle = null;
    }
    this.studioInitialized = false;
    this.projectHubUrls.stop();
  }

  ngOnDestroy() { this.teardownStudio(); }

  onE2EDidDelete(): void {
    this.jobService.refresh(true);
  }

  refresh() {
    this.jobService.refresh();
  }

  openDetail(job: TaskInfo) {
    this.onTaskDetailTabChange(null);
    this.routeInspectorTab.set(null);
    if (this.featureFlags.vsCodeLayout()) {
      this.studioTabState.open({ kind: 'task', taskKey: job.taskKey });
    }
    this.jobSelection.openDetailAfterPaint(job);
  }
  closeDetail() {
    this.jobSelection.closeDetail();
  }
  retryDetailLoad() {
    this.jobSelection.retryDetailLoad();
  }
  isSelectedJob(job: TaskInfo): boolean {
    return this.jobSelection.isSelected(job);
  }

  // Cycle 10c: triage panel + j/k navigation + auto-advance delegated
  // --- studio slim tab-bar triage cluster ---------------------------------
  // Mirror of the kanban detail-header's primary + overflow cluster, anchored
  // in the studio shell's slim tab-bar header (the VS Code layout hides
  // <app-detail-header>, so the cluster needs its own seat there). All
  // actions route through the same TriageController paths as the kanban
  // panel; this is purely a second render site.
  // AGT-3670: a Reviewer holds no lane move, edit, or delete; the overview's
  // review panel carries its one decision.
  readonly studioTriagePrimary = computed<TriageButton | null>(() => {
    const sel = this.selectedJob();
    if (sel?.info.creationSource === 'environment-health' && sel.info.id.startsWith('health-')) return null;
    return sel && sel.info.parkedBlocker?.blockerType !== 'gate-infrastructure'
      && !this.reviewerSession.reviewsOnly(sel.info.projectName)
      ? primaryActionForTask(sel.info) : null;
  });
  readonly studioTriageOverflow = computed<TriageButton[]>(() => {
    const sel = this.selectedJob();
    if (sel?.info.creationSource === 'environment-health' && sel.info.id.startsWith('health-')) return [];
    return sel && sel.info.parkedBlocker?.blockerType !== 'gate-infrastructure'
      && !this.reviewerSession.reviewsOnly(sel.info.projectName)
      ? overflowActionsFor(sel.info.state) : [];
  });
  /**
   * State-dependent presentation for the studio Human Review acceptance primary
   * (`mark-done`). Null for every other primary. When the work has already
   * landed it carries the landed-status pill text and relabels "Merge into
   * Develop" to "Accept"; the computed `integration` field is the only
   * target-membership proof. A live released-to-main hint can refine the wording.
   */
  readonly studioMergeAcceptView = computed<MergeAcceptView | null>(() => {
    const sel = this.selectedJob();
    const p = this.studioTriagePrimary();
    if (!sel || !p || p.id !== 'mark-done') return null;
    return mergeAcceptViewFor(sel.info, this.jobDetailSig()?.landedState() ?? null);
  });
  /** Effective studio primary label (state-aware for the Human Review acceptance). */
  readonly studioPrimaryLabel = computed(() => {
    const p = this.studioTriagePrimary();
    if (!p) return '';
    return this.studioMergeAcceptView()?.acceptLabel ?? p.label;
  });
  /**
   * A missing integration verdict keeps the acceptance primary held while
   * Git is loading. A fresh integrated or not-applicable verdict already
   * proves Accept is safe; provenance may refine the explanation later.
   */
  readonly studioPrimaryAwaitingGit = computed(() => {
    const p = this.studioTriagePrimary();
    if (!p || p.id !== 'mark-done') return false;
    if (!acceptanceRequiresIntegration(this.selectedJob()!.info)) return false;
    const status = this.selectedJob()?.info.integration?.status;
    if (status === 'integrated' || status === 'not-applicable') return false;
    return this.jobDetailSig()?.gitInfoLoading() ?? false;
  });
  readonly studioPrimaryBlockedByIntegration = computed(() => {
    if (this.studioTriagePrimary()?.id !== 'mark-done') return false;
    if (!acceptanceRequiresIntegration(this.selectedJob()!.info)) return false;
    const status = this.selectedJob()?.info.integration?.status;
    return status !== 'integrated' && status !== 'not-applicable';
  });
  /**
   * AGT-3704: the reason a Human Review Accept is held or was refused, with
   * the one action that resolves it, rendered before the Accept button.
   */
  readonly studioAcceptanceRefusal = computed(() => {
    const info = this.selectedJob()?.info;
    if (!info || this.studioTriagePrimary()?.id !== 'mark-done' || this.studioPrimaryDecisionRefusal()) return null;
    return acceptanceRefusalFor(info, this.acceptanceRefusals.forCard(info),
      this.studioPrimaryAwaitingGit(), this.acceptanceReadiness.itemFor(info));
  });
  /** AGT-2795: the decision lane guard's refusal for the studio primary move. */
  readonly studioPrimaryDecisionRefusal = computed(() => {
    const sel = this.selectedJob();
    return sel ? triageDecisionRefusal(sel.info, this.studioTriagePrimary()) : null;
  });
  readonly studioTriageHasActions = computed(
    () => this.studioTriagePrimary() !== null || this.studioTriageOverflow().length > 0 || this.studioCommitActionsAvailable(),
  );
  /**
   * AGT-2819: view models for the extracted `<app-studio-tab-actions>` strip.
   * The decisions stay here because they read the embedded task-detail instance
   * this shell owns; the strip only renders them.
   */
  readonly studioTabActionsTask = computed<TaskDetail | null>(() => {
    if (this.studioTabState.activeTab()?.kind !== 'task') return null;
    if (this.detailPreview() || this.detailLoading() || this.detailLoadError()) return null;
    const selected = this.selectedJob();
    return selected?.info.creationSource === 'environment-health' && selected.info.id.startsWith('health-')
      ? null : selected;
  });

  readonly studioProjectedContentHidden = computed(() => {
    const kind = this.studioTabState.activeTab()?.kind;
    return kind === 'structure' || kind === 'magazine' || kind === 'team' || kind === 'graph';
  });

  readonly studioTabActionsPager = computed<StudioTabPager>(() => ({
    position: this.slimPagerPosition(),
    total: this.slimPagerTotal(),
    laneState: this.studioPagerLaneState(),
  }));

  readonly studioTabActionsTriage = computed<StudioTabTriage>(() => {
    const primary = this.studioTriagePrimary();
    const label = this.studioPrimaryLabel();
    return {
      hasActions: !!this.selectedJob()?.info.projectName || this.studioTriageHasActions(),
      primaryId: primary?.id ?? null,
      primaryLabel: label,
      primaryTooltip: this.studioPrimaryDecisionRefusal()
        ?? (this.studioPrimaryBlockedByIntegration()
          ? acceptanceHoldReason(this.selectedJob()!.info)
          : this.studioAcceptanceRefusal()
            ? acceptanceRefusalTooltip(this.studioAcceptanceRefusal()!)
            : taskDetailPrimaryShortcutTooltip(this.studioMergeAcceptView()?.statusTooltip || label)),
      awaitingGit: this.studioPrimaryAwaitingGit(),
      blockedByIntegration: this.studioPrimaryBlockedByIntegration(),
      blockedByDecision: !!this.studioPrimaryDecisionRefusal(),
      actingId: this.studioTriageActingId(),
      menuItems: this.studioTriageMenuItems(),
      refusal: this.studioAcceptanceRefusal(),
    };
  });

  /** Pager arrows in the tab-action strip; they always act on the open task. */
  onStudioPagerPrev(): void {
    const sel = this.selectedJob();
    if (sel) this.onTriagePrev(sel.info);
  }
  onStudioPagerNext(): void {
    const sel = this.selectedJob();
    if (sel) this.onTriageNext(sel.info);
  }

  studioCommitActionsAvailable(): boolean {
    return this.selectedJob() !== null && !!this.jobDetailRef?.commitActionsAvailable();
  }
  studioTriageMenuItems(): MenuItem[] {
    const blocked = this.updateClient.mutationsBlocked();
    const info = this.selectedJob()?.info;
    const items = this.studioTriageOverflow().map<MenuItem>(b => ({
      kind: 'row',
      id: b.id,
      label: b.label,
      danger: b.variant === 'danger',
      disabled: blocked,
      ...(info ? triageDecisionRowState(info, b) : {}),
    }));
    if (info?.projectName) items.push({ kind: 'row', id: 'show-in-graph', label: 'Show in graph' });
    // AGT-5029: the operator mark "run alone in this project".
    if (info) items.push(...exclusiveMenuItems(info, blocked, items.length > 0));
    if (this.studioCommitActionsAvailable()) {
      if (items.length > 0) items.push({ kind: 'separator' });
      items.push(
        {
          kind: 'row',
          id: 'generate-commit-message',
          label: this.jobDetailRef?.generatingMsg() ? 'Generating Commit Message...' : 'Generate Commit Message',
          disabled: blocked || !!this.jobDetailRef?.generatingMsg() || !!this.jobDetailRef?.committing(),
        },
        {
          kind: 'row',
          id: 'add-commit',
          label: this.jobDetailRef?.committing() ? 'Committing...' : 'Add Commit...',
          hint: this.jobDetailRef?.commitMessage().trim() ? 'Draft ready' : undefined,
          disabled: blocked || !!this.jobDetailRef?.generatingMsg() || !!this.jobDetailRef?.committing(),
        },
      );
    }
    return items;
  }

  onStudioTriagePrimary(): void {
    const sel = this.selectedJob();
    const p = this.studioTriagePrimary();
    if (!sel || !p) return;
    // Hold git-dependent acceptance until the branch/merge status has loaded, so
    // a click cannot trigger a merge while the label is still a guess (AGT-2006).
    if (this.studioPrimaryAwaitingGit() || this.studioPrimaryBlockedByIntegration()
      || this.studioPrimaryDecisionRefusal() || this.studioAcceptanceRefusal()?.replacesAccept) return;
    this.dispatchStudioTriage(sel.info, p);
  }

  onStudioTriageMenuItemClick(ev: MenuItemClickEvent): void {
    if (ev.id === 'show-in-graph') {
      const info = this.selectedJob()?.info;
      if (info?.projectName) this.studioTabState.open({ kind: 'graph', projectName: info.projectName,
        options: { focus: `card:${info.key ?? info.id}` } });
      return;
    }
    if (ev.id === 'generate-commit-message') {
      this.jobDetailRef?.generateCommitMessage();
      return;
    }
    if (ev.id === 'add-commit') {
      this.jobDetailRef?.addCommitFromMenu();
      return;
    }
    const button = exclusiveTriageButton(ev.id) ?? this.studioTriageOverflow().find(b => b.id === ev.id);
    const sel = this.selectedJob();
    if (!sel || !button) return;
    if (button.id === 'delete') {
      this.onDeleteFromDetail(sel.info);
      return;
    }
    this.dispatchStudioTriage(sel.info, button);
  }

  private dispatchStudioTriage(info: TaskInfo, button: TriageButton): void {
    const id = button.id;
    if (id === 'reissue-escalated' || id === 'accept-escalated') return this.jobDetailRef?.onTriageAction({ id, label: button.label, intent: button.intent });
    switch (button.intent.kind) {
      case 'move':
        this.onTriageMove(info, { targetState: button.intent.targetState, actionId: id });
        return;
      case 'moveToTop':
        this.onTriageMoveToTop(info, { actionId: id });
        return;
      case 'delete':
        this.onTriageDelete(info, { actionId: id });
        return;
      case 'start':
        this.onTriageStart(info, { actionId: id });
        return;
      case 'stop': this.jobDetailRef?.stopJob(); return;
      case 'exclusive': this.onTriageExclusive(info, button.intent.on); return;
      case 'editPrompt':
      case 'showActivity':
        return;
    }
  }

  // to TriageController. The shell forwards events from TaskDetailComponent.
  onTriageMove(info: TaskInfo, ev: { targetState: string; actionId: string }) {
    this.triage.move(info, ev);
  }
  onTriageMoveToTop(info: TaskInfo, ev: { actionId: string }) {
    this.triage.moveToTop(info, ev);
  }
  onTriageDelete(info: TaskInfo, ev: { actionId: string }) {
    this.triage.delete(info, ev);
  }
  onTriageStart(info: TaskInfo, ev: { actionId: string }) {
    this.triage.start(info, ev);
  }
  /** AGT-5029: mark the card to run alone in its project, or allow parallel runs again. */
  onTriageExclusive(info: TaskInfo, on: boolean) {
    void this.exclusiveMark.apply(info, on).then(changed => { if (changed) this.onFileSaved(); });
  }
  onTriageNext(info: TaskInfo) {
    // Pager / cursor navigation reuses the current task tab (see the
    // studio-shell mirror effect) instead of stacking a fresh tab per step.
    if (this.triage.next(info)) this.laneNavRetarget = true;
  }
  onTriagePrev(info: TaskInfo) {
    if (this.triage.prev(info)) this.laneNavRetarget = true;
  }

  // Cycle 10b: board-mutation handlers delegate to BoardMutationsService.
  onJobDrop(event: { jobId: string; watchPath: string; targetState: string; targetIndex: number }) {
    this.boardMutations.moveJob(event);
  }
  onJobReorder(event: { state: string; jobs: { jobId: string; watchPath: string }[] }) {
    this.boardMutations.reorderJobs(event);
  }
  onDeleteFromBoard(job: TaskInfo) {
    this.boardMutations.deleteFromBoard(job);
  }

  /**
   * F5: bubble-up from <app-job-card>'s "Move to top" affordance.
   * Promotes the card to position 1 in the runner queue. Re-uses the
   * existing `moveJobToTop` round-trip — same endpoint the detail-view
   * "Do Next" already drove. Toasts on success so the operator gets a
   * clear "the runner now sees this first" moment.
   */
  onPickNext(job: TaskInfo) {
    this.jobService.moveJobToTop(job.id, job.watchPath).subscribe({
      next: () => {
        this.notifications.success(
          `"${job.title || job.id}" moved to the top of its project's Ready queue`,
          'Move to top',
        );
        this.refresh();
      },
      error: (err) => {
        this.errorDialog.show(err, {
          title: 'Failed to bump task',
          fallbackMessage: 'Failed to bump task to the front of the queue',
          source: `Task ${job.id}`,
        });
      },
    });
  }
  onDeleteFromDetail(info: TaskInfo) {
    this.boardMutations.deleteFromDetail(info);
  }
  /** Lane dropdown navigation forwarded from the kanban detail view
   *  (navigation-only; the open task is never moved here). */
  onNavigateLane(lane: string) {
    this.jobSelection.navigateToLane(lane);
  }
  onArchiveAll() {
    this.boardMutations.archiveAllCompleted(this.filteredGrouped().completed);
  }

  closeStudioTab(tab: StudioTab): void {
    this.studioTabState.close(studioTabKey(tab));
  }

  /**
   * Load (or reload) watch paths plus registered projects into `watchPaths`. Runs once at
   * boot (no board refresh: boot already reads the board, AGT-3088) and again
   * whenever a project is deleted from the studio shell: the deleted project's
   * entry is gone server-side, so re-pulling drops its name from `projectNames()`
   * (no ghost picker / tree row) and the board refresh clears its now-empty
   * lanes. Also re-purges stale board filters and persisted tabs.
   */
  loadWatchPaths(refreshBoard = true): void {
    const restoreInitialRoute = !this.watchPathsLoaded();
    const initialTab = this.studioTabState.activeTab();
    this.jobService.getProjectPaths().subscribe({
      next: (entries) => {
        this.watchPaths.set(entries);
        this.watchPathsLoaded.set(true);
        if (entries.length > 0) this.createJobForm.newWatchPath = entries[0].path;

        // Purge stale project names that survived a registry rename / delete in
        // localStorage (board filter) and persisted tabs.
        const validNames = new Set(entries.map(e => e.name));
        this.boardFilters.purgeStaleProjects(validNames);
        this.studioTabState.purgeStaleProjectTabs(validNames);

        // The deep-link hash listener can fire before watch paths are
        // known (e.g. on a hard reload of `#/projects/<slug>`); resolving
        // the slug → project name needs the watch-path list, so re-apply
        // once entries are available.
        if (restoreInitialRoute && this.studioTabState.activeTab() === initialTab) {
          const studioHandled = this.syncStudioRouteFromHash();
          if (!studioHandled) this.applyProjectShellHash();
        }

        // Refresh the board so a deleted project's jobs disappear right away
        // rather than on the next live-update tick.
        if (refreshBoard) this.jobService.refresh(true);
      },
      error: (err) => {
        this.errorDialog.show(err, {
          title: 'Failed to load projects',
          fallbackMessage: 'Failed to load projects',
          source: 'Project list',
        });
      },
    });
  }
  openCreate(targetState?: string) {
    if (this.updateClient.mutationsBlocked()) return;
    this.createJobForm.open({
      watchPaths: this.watchPaths(),
      activeProjects: this.activeProjects(),
      targetState,
    });
  }
  onSearchInput(event: Event) {
    const value = (event.target as HTMLInputElement).value;
    this.boardFilters.setSearchQuery(value);
  }

  setSearchQuery(value: string) {
    this.boardFilters.setSearchQuery(value);
  }

  clearSearch() {
    this.boardFilters.clearSearch();
  }

  /**
   * Toggle the orchestrator feed overlay. Picks the project to show by
   * preferring (1) the currently open detail's project, (2) the first
   * active project filter, (3) the first known watch path. Closes the
   * overlay if it is already open.
   */
  toggleOrchFeed(): void {
    if (this.orchFeedProject() !== null) {
      this.projectOverlays.closeOrchFeed();
      return;
    }
    const project = this.pickOrchFeedProject();
    if (!project) return;
    this.projectOverlays.openOrchFeed(project);
  }

  closeOrchFeed(): void {
    this.orchFeedProject.set(null);
  }

  openWorkspaceFeed(): void {
    this.orchestratorFeedStore.markAlertsSeen();
    this.studioTabState.open({ kind: 'feed' });
  }

  /**
   * Project the orchestrator side sheet should align to. Tracks the
   * currently open detail's project so flipping into a task and then
   * opening the side sheet picks the right thread automatically. When
   * no detail is open, falls back to the first active or first known
   * project the same way the feed overlay does.
   */
  readonly orchSideSheetPreferredProject = computed<string | null>(() => {
    const page = this.pageContext.activePage();
    if (page?.projectName) return page.projectName;
    const detail = this.selectedJob();
    if (detail?.info?.projectName) return detail.info.projectName;
    const active = [...this.activeProjects()];
    if (active.length > 0) return active[0];
    const watchPaths = this.watchPaths();
    return watchPaths.length > 0 ? watchPaths[0].name : null;
  });

  /**
   * Live CLI run in scope for the orchestrator side sheet's "where am I"
   * header. When a task detail is open we report that task's own run;
   * otherwise (board scope) we surface the running task in the preferred
   * project so the operator sees "a run is live" the moment they open the
   * orchestrator on a busy project. Null when nothing is executing in scope.
   */
  readonly orchSideSheetActiveRun = computed<{ model: string | null; startedAt: string | null } | null>(() => {
    const detail = this.selectedJob();
    if (detail?.info) {
      const exec = detail.info.execution;
      return exec && exec.status === 'running'
        ? { model: exec.model, startedAt: exec.startedAt }
        : null;
    }
    const project = this.orchSideSheetPreferredProject();
    if (!project) return null;
    const running = this.jobService
      .jobs()
      .find((j) => j.projectName === project && j.state === TaskState.Progress && j.execution?.status === 'running');
    const exec = running?.execution;
    return exec ? { model: exec.model, startedAt: exec.startedAt } : null;
  });

  orchChatTooltip(): string {
    const project = this.orchSideSheetPreferredProject();
    return project ? `Toggle orchestrator chat for "${project}"` : 'No project selected';
  }

  toggleOrchestratorChat(): void {
    this.orchestratorPanel.setOpen(!this.orchestratorPanel.open());
  }

  openOrchestratorChat(): void {
    this.orchestratorPanel.setOpen(true);
  }

  onNavigateToChatContext(contextKey: string): void {
    if (contextKey === 'global') {
      this.studioTabState.activateAllProjectsBoard();
      return;
    }
    if (contextKey.startsWith('project:')) {
      this.studioTabState.open({ kind: 'board', projectName: contextKey.slice('project:'.length) });
      return;
    }
    if (!contextKey.startsWith('task:')) return;
    const slash = contextKey.indexOf('/');
    if (slash < 0) return;
    const projectName = contextKey.slice('task:'.length, slash);
    const taskKey = contextKey.slice(slash + 1);
    const task = this.jobService.jobs().find(item => item.projectName === projectName
      && (item.taskKey === taskKey || item.displayKey === taskKey || item.key === taskKey));
    if (task) this.studioTabState.open({ kind: 'task', taskKey: task.taskKey });
  }

  /**
   * Phase: Verbose Debug. The orchestrator side sheet's "🐞" header button
   * fires this with the active task's id + watch path. We fetch the
   * evidence (cli output, run timeline, screenshots, plus the latest job
   * detail for token summary) in parallel and feed it to the shared
   * `<app-verbose-debug-overlay>`. The overlay is read-only; it never
   * mutates state and never starts a run.
   */
  onOpenVerboseDebugFromSheet(event: {
    jobId: string;
    watchPath: string;
    jobTitle: string | null;
  }): void {
    forkJoin({
      detail: this.jobService.getDetail(event.jobId, event.watchPath),
      lines: this.jobService.getJobOutput(event.jobId, event.watchPath),
      runs: this.jobService.getRunTimeline(event.jobId, event.watchPath),
      screenshots: this.jobService.getJobScreenshots(event.jobId, event.watchPath),
    }).subscribe({
      next: ({ detail, lines, runs, screenshots }) => {
        this.verboseDebugContext.set({
          lines: lines ?? [],
          runTimeline: runs ?? null,
          screenshots: screenshots?.screenshots ?? [],
          tokenSummary: detail?.info?.tokenSummary ?? null,
          job: detail?.info ?? null,
        });
      },
      error: (err) => {
        this.errorDialog.show(err, {
          title: 'Verbose Debug failed to load',
          source: `task ${event.jobTitle ?? event.jobId}`,
        });
      },
    });
  }

  closeVerboseDebug(): void {
    this.verboseDebugContext.set(null);
  }

  private selectFetchedDetail(detail: TaskDetail): void {
    this.jobSelection.selectResolvedDetail(detail, 'push');
  }

  /** Open a related task in the detail view. */
  openRelatedJob(event: { jobId: string; watchPath: string }): void {
    const requestToken = ++this.relatedOpenToken;
    this.jobService.getDetail(event.jobId, event.watchPath).subscribe({
      next: (detail) => {
        if (requestToken !== this.relatedOpenToken) return;
        this.selectFetchedDetail(detail);
      },
      error: (err) => {
        if (requestToken !== this.relatedOpenToken) return;
        this.errorDialog.show(err, {
          title: 'Failed to open task',
          source: `task ${event.jobId}`,
        });
      },
    });
  }

  /**
   * Route a click on the bug-confirmation card's "Open task" action to the detail panel.
   */
  onOpenJobDetailFromSheet(event: { jobId: string; watchPath: string }): void {
    this.openRelatedJob(event);
  }

  /**
   * Owning project of a loaded task, or `undefined` while the board feed has
   * not produced it yet. This is task identity, not app scope: the scope the
   * shell follows comes from the tab (see {@link taskTabProjectScope}).
   */
  private taskProjectName(taskKey: string): string | undefined {
    return this.jobService.jobs().find(j => j.taskKey === taskKey)?.projectName ?? undefined;
  }

  /**
   * Map the current `selectedJob` onto a studio editor tab (vsCodeLayout):
   * focus the existing tab when present, otherwise open a fresh one — except
   * for a pager / cursor step (`retargetNav`), which reuses the active task
   * tab in place so walking a lane reloads one tab instead of stacking a
   * trail of them. Extracted from the mirror effect so the open-vs-retarget
   * decision is unit-testable without driving the full app lifecycle.
   */
  private mirrorSelectionToStudioTab(selected: TaskInfo, retargetNav: boolean): void {
    this.studioTabState.open(
      { kind: 'task', taskKey: selected.taskKey },
      retargetNav ? 'replace-current' : 'new',
    );
  }

  /**
   * Project Security panel "Create follow-up task" action (slice 1 of the
   * quality-system mockup). Opens the existing create-job dialog
   * pre-filled with the prompt body the panel composed from the most
   * recent review. The user picks model / target-state / title overrides
   * before submitting; the panel never queues a job behind the user's back.
   */
  onSecurityFollowUp(event: { projectName: string; prefill: string }): void {
    this.createJobForm.openSecurityFollowUp(event, this.watchPaths());
  }

  /**
   * "Open evidence" action: refresh the kanban so the freshly written
   * review is visible at the top of the history list. Slice 1 keeps this
   * deliberately minimal - a true file viewer overlay belongs in a later
   * slice. Today the project's `security/reviews/` folder is the canonical
   * pointer; the panel already shows the rel path next to each row.
   */
  onSecurityOpenEvidence(event: { projectName: string; relPath: string }): void {
    void event;
    // The relPath is rendered in the panel row itself; refresh the kanban
    // so a freshly-queued audit's eventual completion is visible without
    // a manual reload.
    this.refresh();
  }

  /** Refresh the kanban after a security audit was queued so the new job appears. */
  onSecurityAuditQueued(event: { projectName: string; jobId: string }): void {
    void event;
    this.refresh();
  }

  /**
   * Project UX/UI panel "Create follow-up task" / per-row "Task" action
   * (slice 6 of the quality-system mockup). Opens the existing create-job
   * dialog pre-filled with a prompt body the panel composed from the
   * council note or the design overview. The user picks model /
   * target-state / title before submitting.
   */
  onUxuiFollowUp(event: { projectName: string; prefill: string; title: string }): void {
    this.createJobForm.openUxuiFollowUp(event, this.watchPaths());
  }

  /** Refresh the kanban after a UX/UI design action was queued so the new job appears. */
  onUxuiActionQueued(event: { projectName: string; action: string; jobId: string }): void {
    void event;
    this.refresh();
  }

  onOpenWorkbenchWiki(projectName: string, request: { relPath: string; reuse: 'replace-current' | 'new' }): void {
    if (!this.projectHubUrls.openWikiPage(projectName, request.relPath, request.reuse)) {
      this.notifications.error(`Could not open ${request.relPath} in the project Wiki.`, 'Wiki navigation');
    }
  }

  isDocumentTabActive(): boolean {
    const tab = this.studioTabState.activeTab();
    return tab?.kind === 'workbench' || (tab?.kind === 'hub' && tab.section === 'wiki');
  }

  onWorkbenchOverviewOpen(event: { projectName: string; workbench: { id: string; title: string; key?: string | null } }): void {
    const { projectName, workbench } = event;
    this.studioTabState.open({ kind: 'workbench', projectName, workbenchId: workbench.id,
      title: workbench.title, key: workbench.key ?? undefined });
  }

  private pickOrchFeedProject(): string | null {
    const detail = this.selectedJob();
    if (detail?.info?.projectName) return detail.info.projectName;
    const active = [...this.activeProjects()];
    if (active.length > 0) return active[0];
    const watchPaths = this.watchPaths();
    return watchPaths.length > 0 ? watchPaths[0].name : null;
  }

  // Cycle 9g: project-overlay open/close + URL-hash sync delegated to
  // ProjectOverlaysService. The shell keeps thin pass-through methods
  // because external entry points (project-tabs, kanban project chip)
  // still go through it.
  openProjectShell(name: string, rail: ProjectRailKey = DEFAULT_PROJECT_RAIL_KEY): void {
    this.projectOverlays.openProjectShell(name, rail, this.watchPaths());
  }
  closeProjectShell(): void {
    this.projectOverlays.closeProjectShell();
  }
  openAnalysisReport(project: string, reportId: string): void {
    this.projectOverlays.openAnalysisReport(project, reportId);
  }
  closeAnalysisReport(): void {
    this.projectOverlays.closeAnalysisReport();
  }
  private applyProjectShellHash(fromHistory = false): void {
    if (this.featureFlags.vsCodeLayout()) {
      this.projectHubUrls.applyHash(fromHistory);
    } else {
      this.projectOverlays.syncShellFromHash(this.watchPaths());
    }
    this.projectOverlays.syncFeedFromHash(this.watchPaths());
  }

  private syncStudioRouteFromHash(fromHistory = false): boolean {
    if (!this.featureFlags.vsCodeLayout()) return false;
    const route = parseStudioRoute(window.location.hash);
    if (!route) {
      const legacyTask = new URLSearchParams(window.location.search).get('task')
        || new URLSearchParams(window.location.search).get('job');
      if (legacyTask) {
        this.pendingStudioTaskReference = legacyTask;
        return true;
      }
      this.studioRouteReady.set(true);
      return false;
    }
    this.studioRouteReady.set(false);

    if (route.kind === 'hub') {
      if (this.projectHubUrls.applyHash(fromHistory)) {
        this.studioRouteReady.set(true);
      }
      return true;
    }

    const handle = 'projectSlug' in route ? route.projectSlug : null;
    const registryProject = handle
      ? this.projectLookup.allProjects().find(project => project.id.toLowerCase() === handle.toLowerCase()) : null;
    const projectName = registryProject?.displayName
      ?? this.watchPaths().find(entry => studioProjectSlug(entry.name) === handle)?.name ?? null;
    if (handle && !projectName) {
      if (this.watchPathsLoaded() && this.projectLookup.loaded()) {
        this.studioTabState.activateAllProjectsBoard();
        this.notifications.info('This project is unavailable or archived. Restore an archived project in Workspace Settings.',
          'Project unavailable');
        this.studioRouteReady.set(true);
      }
      return true;
    }

    switch (route.kind) {
      case 'board':
        this.studioTabState.open({ kind: 'board', projectName: projectName ?? '__all__' });
        break;
      case 'feed':
        this.studioTabState.open({ kind: 'feed' });
        break;
      case 'decision-record':
        this.studioTabState.open(route);
        break;
      case 'decision-desk':
        this.studioTabState.open({ kind: 'decision-desk' });
        break;
      case 'magazine': {
        const canonical = studioRouteForTab(route);
        if (canonical) replaceStudioRoute(canonical);
        this.studioTabState.open(route);
        break;
      }
      case 'chat-history': {
        // Retired tab: the session list lives in the sidebar Chats panel.
        // Open it and put the URL back on the surface the editor shows.
        this.studioPanelState.open('chats');
        const tab = this.studioTabState.activeTab();
        const canonical = tab && tab.kind !== 'hub' ? studioRouteForTab(tab, null) : null;
        replaceStudioRoute(canonical ?? '/board');
        break;
      }
      case 'graph': {
        const tab = { kind: 'graph' as const, projectName, options: route.options };
        const id = projectName ? this.projectLookup.getProjectDisplay(projectName).id : null;
        const canonical = studioRouteForTab(tab, null, id);
        if (id && canonical) replaceStudioRoute(canonical);
        this.studioTabState.open(tab);
        break;
      }
      case 'workbench':
        if (fromHistory) {
          this.studioTabState.restoreDocumentRoute({
            kind: 'workbench', projectName: projectName!, workbenchId: route.workbenchId, objectFocus: route.objectFocus,
          });
        } else {
          this.studioTabState.open({
            kind: 'workbench', projectName: projectName!, workbenchId: route.workbenchId, objectFocus: route.objectFocus,
          }, 'new');
        }
        break;
      case 'workbenches':
        this.studioTabState.open({ kind: 'workbenches', projectName });
        if (route.legacy) {
          replaceStudioRoute(projectName
            ? `/projects/${studioProjectSlug(projectName)}/workbenches`
            : '/workbenches');
        }
        break;
      case 'team':
        this.studioTabState.open(route);
        break;
      case 'deployment-dashboard':
        this.studioTabState.open({ kind: 'deployment-dashboard' });
        break;
      case 'structure':
        this.studioTabState.open({ kind: 'structure', ...(projectName ? { projectName } : {}) });
        break;
      case 'task':
        this.routeDetailTab.set(route.tab);
        this.routeInspectorTab.set(route.inspector);
        this.pendingStudioTaskReference = route.reference;
        this.jobSelection.restoreFromUrl(fromHistory);
        return true;
      case 'workspace-settings':
        if (!this.workspaceOverlays.settingsOpen()) {
          this.studioRouteReady.set(true);
          return false;
        }
        this.studioTabState.open({ kind: 'workspace-settings' });
        break;
    }
    this.pendingStudioTaskReference = null;
    this.studioRouteReady.set(true);
    return true;
  }

  onTaskDetailTabChange(tab: TaskDetailRouteTab | null): void {
    this.routeDetailTab.set(tab);
    this.jobSelection.loadResourcesForTab(tab);
  }

  onTaskInspectorTabChange(tab: TaskInspectorRouteTab): void {
    this.routeInspectorTab.set(tab);
  }
  /**
   * AGT-2067 — settings-gear on the embedded URL preview deep-links to the
   * Project Settings, where URL Preview quick setup is the first section.
   */
  onOpenUrlPreviewSettings(e: { projectName: string }): void {
    this.studioTabState.open({ kind: 'hub', projectName: e.projectName, section: 'settings' });
  }

  private openWorkspaceSettingsInStudio(section: WorkspaceSettingsSection): void {
    // The editor tab is mounted only in Studio layout.
    this.workspaceOverlays.open(section);
    if (this.featureFlags.vsCodeLayout()) this.studioTabState.open({ kind: 'workspace-settings' });
  }

  private toggleWorkspaceSettingsInStudio(section: WorkspaceSettingsSection): void {
    const alreadyActive =
      this.studioTabState.activeTab()?.kind === 'workspace-settings' &&
      this.workspaceOverlays.section() === section;
    if (alreadyActive) {
      this.studioTabState.close(studioTabKey({ kind: 'workspace-settings' }));
      this.workspaceOverlays.close();
      return;
    }
    this.openWorkspaceSettingsInStudio(section);
  }

  // Cycle 9g: workspace settings open/close + URL-hash sync delegated to
  // WorkspaceOverlaysService. In Studio layout the same state renders in a
  // normal editor tab; legacy layout keeps the modal shell.
  openWorkspaceSettings(): void {
    if (this.featureFlags.vsCodeLayout()) {
      this.openWorkspaceSettingsInStudio('overview');
      return;
    }
    this.workspaceOverlays.openSettings();
  }
  toggleWorkspaceSettings(): void {
    if (this.featureFlags.vsCodeLayout()) {
      this.toggleWorkspaceSettingsInStudio('overview');
      return;
    }
    this.workspaceOverlays.toggleSettings();
  }
  openWorkspaceTokens(): void {
    if (this.featureFlags.vsCodeLayout()) {
      this.openWorkspaceSettingsInStudio('tokens');
      return;
    }
    this.workspaceOverlays.openTokens();
  }
  closeWorkspaceTokens(): void {
    this.workspaceOverlays.closeTokens();
  }
  openWorkspaceScreenshots(): void {
    if (this.featureFlags.vsCodeLayout()) {
      this.openWorkspaceSettingsInStudio('screenshots');
      return;
    }
    this.workspaceOverlays.openScreenshots();
  }
  closeWorkspaceScreenshots(): void {
    this.workspaceOverlays.closeScreenshots();
  }
  toggleWorkspaceScreenshots(): void {
    if (this.featureFlags.vsCodeLayout()) {
      this.toggleWorkspaceSettingsInStudio('screenshots');
      return;
    }
    this.workspaceOverlays.toggleScreenshots();
  }
  openCliAdmin(): void {
    if (this.featureFlags.vsCodeLayout()) {
      this.openWorkspaceSettingsInStudio('caps');
      return;
    }
    this.workspaceOverlays.openCliAdmin();
  }
  closeCliAdmin(): void {
    this.workspaceOverlays.closeCliAdmin();
  }
  toggleCliAdmin(): void {
    if (this.featureFlags.vsCodeLayout()) {
      this.toggleWorkspaceSettingsInStudio('caps');
      return;
    }
    this.workspaceOverlays.toggleCliAdmin();
  }

  /**
   * "Open task" link inside the workspace reel lightbox: close the
   * reel overlay, navigate the side panel to the screenshot's
   * originating job. Mirrors the open-task pattern used by the
   * orchestrator feed.
   */
  onOpenTaskFromReel(s: Pick<TaskScreenshot, 'jobId' | 'watchPath'>): void {
    this.closeWorkspaceScreenshots();
    if (!s?.jobId || !s?.watchPath) return;
    this.jobService.getDetail(s.jobId, s.watchPath).subscribe({
      next: (detail) => this.jobSelection.selectResolvedDetail(detail, 'push'),
      error: () => {
        /* keep the user where they were */
      },
    });
  }

  /**
   * "By project" usage row clicked inside the CLI-Management usage detail:
   * close the global workspace-settings overlay, then open that project's
   * Settings rail. Routing through `openProjectShell` keeps navigation
   * shell-coordinated rather than letting a leaf component write the hash.
   * The overlay must be closed explicitly first because the project-shell
   * hash push does not fire a hashchange that would auto-close it.
   */
  onOpenProjectSettingsFromUsage(name: string): void {
    if (!name) return;
    this.workspaceOverlays.close();
    if (this.featureFlags.vsCodeLayout()) {
      this.studioTabState.open({ kind: 'hub', projectName: name, section: 'settings' });
    } else {
      this.openProjectShell(name, 'settings');
    }
  }

  /**
   * Task link clicked in the remote hosts panel: close the global workspace-settings home, then open the owning
   * task's detail panel. Mirrors `onOpenTaskFromReel`; routing through the
   * shell keeps `selectedJob` + the URL query the single owner of detail
   * navigation rather than letting a leaf component drive it.
   */
  onOpenTaskFromSession(ref: { jobId: string; watchPath: string; projectId?: string }): void {
    this.workspaceOverlays.close();
    if (!ref?.jobId || !(ref.watchPath || ref.projectId)) return;
    const detail = ref.projectId
      ? this.jobService.getDetailByProject(ref.jobId, ref.projectId)
      : this.jobService.getDetail(ref.jobId, ref.watchPath);
    detail.subscribe({
      next: (detail) => this.jobSelection.selectResolvedDetail(detail, 'push'),
      error: () => {
        /* keep the user where they were */
      },
    });
  }

  cancelCreate() {
    this.createJobForm.cancel();
  }
  submitCreate() {
    this.createJobForm.submit();
  }

  toggleProject(event: { name: string; additive: boolean } | string) {
    if (typeof event === 'string') {
      // Legacy call sites (programmatic invocations) keep their toggle
      // semantics so multi-select remains reachable without a modifier key.
      this.boardFilters.toggleProject(event);
      return;
    }
    this.boardFilters.selectProject(event.name, event.additive);
  }
  isProjectActive(name: string): boolean {
    return this.boardFilters.isProjectActive(name);
  }

  // Pre-bound arrow-function aliases for child components that take a
  // predicate-style input (e.g. <app-project-tabs>). Using arrows keeps
  // `this` correct without per-call .bind().
  readonly isProjectActiveFn = (name: string) => this.isProjectActive(name);
  readonly getRunnerIndicatorFn = (name: string) => this.getRunnerIndicator(name);
  readonly getAutoInfoFn = (name: string) => this.getAutoInfo(name);
  readonly getProjectTokenChipFn = (name: string) => this.getProjectTokenChip(name);
  readonly identityFor = (name: string) => projectIdentity(name);

  private getProjectTokenChip(name: string) {
    return buildProjectTokenChip(this.jobService.jobs(), name);
  }

  getRunnerIndicator(name: string): ProjectRunnerIndicator | null {
    return projectRunnerIndicator(this.jobService.runnerStatus(), name);
  }

  getAutoInfo(name: string) {
    return projectAutoInfo(this.jobService.runnerStatus(), name);
  }

  onToggleAuto(name: string) {
    const mode = projectRunnerMode(name, this.jobService.projectPickupModes(), this.jobService.runnerStatus().projects);
    const newMode = mode === 'auto-continuous' || mode === 'auto-single' ? 'paused' : 'auto';
    this.jobService.setProjectPickupMode(name, newMode).subscribe({
      next: (settings) => {
        this.jobService.recordProjectPickupMode(name, settings.pickupMode ?? newMode);
        if (this.jobService.runnerStatus().projects[name]) this.jobService.refreshRunnerStatus(true);
        // F6: a short toast on auto-pickup mode flips. The chip itself only
        // changes a small dot/label — easy to miss when the click lands by
        // accident. The toast gives the operator a clear "this just changed"
        // moment.
        const verb = newMode === 'paused' ? 'paused' : 'enabled';
        this.notifications.info(`${name} · auto-pickup ${verb}`, 'Runner mode');
      },
      error: (err) => {
        this.errorDialog.show(err, {
          title: 'Failed to change auto-pickup mode',
          fallbackMessage: 'Failed to change auto-pickup mode',
          source: `Project ${name}`,
        });
      },
    });
  }

  /**
   * Project name to attribute the lane-side auto chip to. The chip is
   * meaningful only when there's a single project in scope: either the
   * board is scoped to one project, or every job in the lane belongs to
   * the same project. Otherwise return null so the chip stays hidden.
   */
  laneAutoProject(state: string, jobs: TaskInfo[]): string | null {
    if (state !== TaskState.Progress) return null;
    // Prefer the board's scoped project (Picker selection); fall back to
    // the only project actually in the lane.
    const tab = this.studioTabState.activeTab();
    if (tab?.kind === 'board' && tab.projectName !== '__all__') {
      return tab.projectName;
    }
    if (jobs.length === 0) return null;
    const first = jobs[0].projectName ?? null;
    if (!first) return null;
    return jobs.every((j) => j.projectName === first) ? first : null;
  }

  /** Project selected by the active board tab; null preserves the explicit workspace-wide board. */
  boardProjectScope(): string | null {
    const tab = this.studioTabState.activeTab();
    return tab?.kind === 'board' && tab.projectName !== '__all__' ? tab.projectName : null;
  }

  /** Current runner mode (lookup mirrors the studio-shell header chip). */
  laneAutoMode(state: string, jobs: TaskInfo[]): string {
    const proj = this.laneAutoProject(state, jobs);
    if (!proj) return 'manual';
    return projectRunnerMode(proj, this.jobService.projectPickupModes(), this.jobService.runnerStatus().projects);
  }

  /**
   * Full runner-status snapshot for the lane's auto project (or null when
   * the lane is not project-scoped). Drives the In-Progress lane's status
   * cluster pills (RUNNING / mode / Q:N).
   */
  laneAutoRunner(state: string, jobs: TaskInfo[]) {
    const proj = this.laneAutoProject(state, jobs);
    if (!proj) return null;
    return this.jobService.runnerStatus().projects[proj] ?? null;
  }

  /**
   * F35: resolve the sort strategy that governs a board lane, for the
   * lane-header indicator + drag gate. The board can mix projects in one
   * lane, so we consider the projects that actually have cards in the lane
   * (falling back to the active project filter for an empty lane). When
   * they agree we return that strategy; when they disagree we return
   * `'mixed'`. Empty string means no strategy data is loaded yet.
   */
  laneSortStrategy(state: string, jobs: TaskInfo[]): string {
    const byProject = this.jobService.laneSortStrategies();
    const laneKey = displayStateToLaneKey(state);
    const projects = new Set<string>();
    for (const j of jobs) {
      if (j.projectName) projects.add(j.projectName);
    }
    if (projects.size === 0) {
      for (const p of this.activeProjects()) projects.add(p);
    }
    const strategies = new Set<string>();
    for (const p of projects) {
      const lane = byProject[p]?.[laneKey];
      if (lane) strategies.add(lane);
    }
    if (strategies.size === 0) return '';
    if (strategies.size === 1) return [...strategies][0];
    return 'mixed';
  }

  /**
   * F35: drag-reorder is permitted on lanes whose resolved strategy is
   * `manual` or `lane-entry`. Under `lane-entry` a drag pins a card in place
   * (explicit order) while the rest of the lane keeps flowing by entry time —
   * so reorder must stay enabled for the override to work. While strategy data
   * is still loading (empty string) we keep the historical behaviour and allow
   * reorder so the board never flickers into a disabled state if the settings
   * endpoint is briefly unavailable.
   */
  laneReorderDisabled(state: string, jobs: TaskInfo[]): boolean {
    const strategy = this.laneSortStrategy(state, jobs);
    if (!strategy) return false;
    return !allowsDragReorder(strategy);
  }

  /**
   * 1-Hz wall-clock tick so the RUNNING pill's elapsed-time string
   * (`3m24s`) advances without re-polling /api/runner/status. The lane
   * column reads this from its `nowMs` input; only the lane that renders
   * the RUNNING pill consumes it.
   */
  readonly nowMs = signal(Date.now());
  private nowMsTickHandle: ReturnType<typeof setInterval> | null = null;

  /**
   * AGT-2726 — quiet "as of Xs ago" label for the board's Git-derived state
   * (merge/integration/publish/test-run signals), reusing the same 1 Hz
   * `nowMs` tick the RUNNING pill already ticks off so this needs no extra
   * timer. Null before the background index has produced its first snapshot
   * for any project on the board.
   */
  readonly gitStateAgeLabel = computed(() => {
    const at = this.jobService.gitStateAt();
    if (!at) return null;
    const seconds = Math.max(0, Math.round((this.nowMs() - new Date(at).getTime()) / 1000));
    if (seconds < 60) return `${seconds}s ago`;
    if (seconds < 3600) return `${Math.round(seconds / 60)}m ago`;
    return `${Math.round(seconds / 3600)}h ago`;
  });

  onFileSaved() {
    this.boardMutations.refreshAfterFileSave();
  }
  onProjectChanged(targetWatchPath: string) {
    this.boardMutations.reopenAfterProjectChange(targetWatchPath);
  }

  closeErrorDialog() {
    this.errorDialog.close();
  }

  copyErrorDetails() {
    this.errorDialog.copyActiveError();
  }

  copyErrorButtonLabel(): string {
    switch (this.errorDialog.copyState()) {
      case 'copied':
        return 'Copied';
      case 'failed':
        return 'Copy failed';
      default:
        return 'Copy output';
    }
  }

  openCliConfigFromError() {
    if (!this.selectedJobUsesCopilot()) return;
    this.errorDialog.requestCliConfig();
  }

  // Side-sheet width and collapse functionality
  toggleGroupCollapse(state: string) {
    const current = new Set(this.collapsedGroups());
    if (current.has(state)) {
      current.delete(state);
    } else {
      current.add(state);
    }
    this.collapsedGroups.set(current);
    localStorage.setItem('collapsedGroups', JSON.stringify([...current]));
  }

  isGroupCollapsed(state: string): boolean {
    return this.collapsedGroups().has(state);
  }

  // Cycle 9: per-lane collapse + container focus methods delegate to LaneCollapseService.
  // The shell forwards the lane-id list so the service stays free of
  // the kanban catalogue shape; everything else is straight pass-through.

  toggleLaneCollapse(state: string): void {
    this.laneCollapse.toggleLaneCollapse(state);
  }
  isLaneCollapsed(state: string): boolean {
    return this.laneCollapse.isLaneCollapsed(state);
  }
  expandedLaneCount(group: { lanes: { state: string }[] }): number {
    return this.laneCollapse.expandedLaneCount(group);
  }
  isContainerFocused(id: string): boolean {
    return this.laneCollapse.isContainerFocused(id);
  }
  toggleContainerFocus(id: string): void {
    this.laneCollapse.toggleContainerFocus(
      id,
      this.laneGroups().map((g) => g.id),
    );
  }
  clearContainerFocus(): void {
    this.laneCollapse.clearContainerFocus();
  }

  // Cycle 9: UI-pref methods delegate to UiPreferencesService.
  setTaskNavCollapsed(collapsed: boolean): void {
    this.uiPrefs.setTaskNavCollapsed(collapsed);
  }
  startResize(event: MouseEvent): void {
    this.uiPrefs.startResize(event);
  }
}
