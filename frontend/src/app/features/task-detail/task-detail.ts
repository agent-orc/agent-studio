import { NgTemplateOutlet } from '@angular/common';
import { RelatedLayoutComponent } from '../focus-graph/related-layout/related-layout';
import { EvidenceRouteFocusService } from '../../services/evidence-route-focus.service';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef, ElementRef, Injector, afterNextRender, viewChild,
  computed,
  HostListener,
  inject,
  input,
  output,
  signal, effect, linkedSignal, untracked,
  OnDestroy,
  ViewChild, ViewEncapsulation,
} from '@angular/core';
import type { Subscription } from 'rxjs';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { FormsModule } from '@angular/forms';
import type {
  TaskDetail,
  WatchPathEntry,
  CliSettings,
  CliType,
  ReviewEvidenceEntry, PromptEnrichmentReport,
} from '../../models/task.model';
import { CLI_TYPES, TaskState, isTerminalTaskState } from '../../models/task.model';
import type { CliModelInfo } from '../../features/cli';
import { TaskService } from '../../services/task.service';
import { CliCatalogStore } from '../cli';
import { ErrorDialogService } from '../../services/error-dialog.service';
import { ClientService } from '../../services/client.service';
import { NowTickService } from '../../services/now-tick.service';
import { LayoutPanesService } from './services/layout-panes.service';
import { TaskArtifactsService } from './services/task-artifacts.service';
import { TaskSelectionService } from './state/task-selection.service';
import { TaskResourceStatusComponent } from './components/task-resource-status/task-resource-status.component';
import { ClaudeSessionPollService } from '../polling/services/claude-session-poll.service';
import { SessionEventsPollService } from '../polling/services/session-events-poll.service';
import { RunTimelinePollService } from '../polling/services/run-timeline-poll.service';
import { TaskTimelinePollService } from '../polling/services/task-timeline-poll.service';
import { AgentWorkSummaryPollService } from '../polling/services/agent-work-summary-poll.service';
import { PlanPollService } from '../polling/services/plan-poll.service';
import { TaskPipelinePollService } from '../polling/services/task-pipeline-poll.service';
import { ScreenshotsPollService } from '../polling/services/screenshots-poll.service';
import { GitPaneService } from './services/git-pane.service';
import { shouldShowFailureToast } from './services/run-outcome.util';
import { GitPaneComponent } from './components/git-pane/git-pane/git-pane.component';
import { CliOutputPollService } from '../polling/services/cli-output-poll.service';
import { CommandDeckComponent } from './components/command-deck/command-deck.component';
import { PromptPaneComponent, type PromptPaneTabId } from './components/prompt-pane/prompt-pane.component';
import { LogOverlayComponent } from './components/log-overlay/log-overlay.component';
import { ProtocolPaneComponent } from './components/protocol-pane/protocol-pane/protocol-pane.component';
import { authoritativeDeliveryFacts, deriveProtocolVerdict } from './components/protocol-pane/protocol-verdict';
import { classifyLatestActivityOutcome } from './components/agent-outcome.util';
import { EscalationSummaryComponent } from './components/escalation-summary/escalation-summary.component';
import { ParkedBlockerComponent } from './components/parked-blocker/parked-blocker.component';
import { DecisionCardPanelComponent } from './components/decision-card-panel/decision-card-panel.component';
import { DecisionBlockedNoticeComponent } from './components/decision-blocked-notice/decision-blocked-notice.component';
import { CauseBreakerRecheckComponent } from './components/cause-breaker-recheck/cause-breaker-recheck.component';
import { decisionBlockReason, decisionBlockers } from '../../models/decision-card-presentation';
import { TaskHeaderComponent, type TaskRunControl } from './components/task-header/task-header.component';
import { TaskSummaryTilesComponent } from './components/task-summary-tiles/task-summary-tiles.component';
import { RelationsPaneComponent } from './components/relations-pane/relations-pane.component';
import { SkillReceiptsPanelComponent } from './components/skill-receipts-panel/skill-receipts-panel.component';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { PaneTabsComponent } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import type { MenuItemClickEvent } from '@studio/ui/components/menu/index';
import { isTaskDetailPane, subTabsOfPane, type TaskDetailPane } from '../../core/navigation/task-detail-pane';
import { availableTaskPanes, buildTaskPaneTabs, resolveTaskPane } from './state/task-panes.model';
import type { TaskToolbar } from './state/task-toolbar.model';
import { formatStepDuration } from './components/prompt-pane/overview-pane/overview-pane-formatters';
import { taskPhoneLayout } from './state/phone-layout';
import { ReviewCapabilityBlockersComponent } from '../../components/review-capability-blockers/review-capability-blockers';
import { TaskLiveStatusComponent } from '../../components/task-live-status/task-live-status.component';
import { TaskPreviewComponent } from '../../components/task-preview/task-preview.component';
import { freshestRunInfo, isTaskRunActive } from '../../services/run-activity.util';
import type { TriageActionPayload } from './state/triage-actions.model';
import {
  claudeSessionTooltip, formatDate, formatDateTime, formatMultiplier,
  formatRateWindow, formatResetIn, formatTime, formatTokens, gitCommitCount,
  isCliErrorMessage, rateLimitTooltip, stateLabel,
} from './services/task-detail-formatters';
import { taskDetailPrimaryShortcutAllowed, taskDetailShortcutTargetAllowed, taskNavigationOwnsFocus } from './task-detail-keyboard.util';
import { ArchivedTaskNoticeComponent } from '../retention/components/archived-task-notice/archived-task-notice.component';
import { OlderBriefOfferComponent } from './components/older-brief-offer/older-brief-offer.component';
import { BriefCheckPanelComponent } from './components/brief-check-panel/brief-check-panel.component';
import { BatchDetailComponent } from '../batch-gate/batch-detail/batch-detail';
import { CardEnvironmentBadgesComponent } from '../deployments/components/card-environment-badges/card-environment-badges';
import { TASK_REFERENCE_CHAT_PROVIDER } from '../../services/task-reference-chat.provider';
import { MobileLanePrimaryComponent, type MobileLanePrimary } from './components/mobile-lane-primary/mobile-lane-primary.component';
import { HealthIncidentCardComponent } from './components/health-incident-card/health-incident-card.component';

@Component({
  selector: 'app-task-detail, app-job-detail',
  standalone: true,
  imports: [RelatedLayoutComponent, NgTemplateOutlet, DisclosureMarkerComponent,
    FormsModule,
    GitPaneComponent,
    CommandDeckComponent,
    PromptPaneComponent,
    LogOverlayComponent,
    ProtocolPaneComponent,
    EscalationSummaryComponent,
    ParkedBlockerComponent,
    DecisionCardPanelComponent,
    DecisionBlockedNoticeComponent, CauseBreakerRecheckComponent,
    TaskHeaderComponent, TaskSummaryTilesComponent, RelationsPaneComponent, SkillReceiptsPanelComponent, PaneTabsComponent,
    TaskLiveStatusComponent,
    ReviewCapabilityBlockersComponent,
    TaskPreviewComponent,
    ArchivedTaskNoticeComponent,
    OlderBriefOfferComponent,
    BriefCheckPanelComponent,
    TaskResourceStatusComponent, BatchDetailComponent, CardEnvironmentBadgesComponent,
    MobileLanePrimaryComponent, HealthIncidentCardComponent,
  ],
  providers: [
    TASK_REFERENCE_CHAT_PROVIDER,
    LayoutPanesService,
    ClaudeSessionPollService,
    SessionEventsPollService,
    RunTimelinePollService,
    TaskTimelinePollService,
    AgentWorkSummaryPollService,
    PlanPollService,
    TaskPipelinePollService,
    ScreenshotsPollService,
    GitPaneService,
    CliOutputPollService,
    TaskArtifactsService,
  ],
  // Polling services use signals, so OnPush prunes unrelated detail work.
  changeDetection: ChangeDetectionStrategy.OnPush,
  // Keep styles global to this subtree so the still-inline class rules
  // (.pane*, .detail*, .inspector*, .notes-panel*, .sidebar-card*, …)
  // continue to reach the now-extracted sub-components without having
  // to copy each block into its own .scss. Step 9 (per-component
  // styles) can flip this back to default once all blocks have moved.
  encapsulation: ViewEncapsulation.None,
  templateUrl: './task-detail.html',
  styleUrl: './task-detail.scss',
})
export class TaskDetailComponent implements OnDestroy {
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);
  private readonly gitPane = viewChild(GitPaneComponent);
  readonly phone = taskPhoneLayout();
  private jobService = inject(TaskService);
  private catalogStore = inject(CliCatalogStore);
  private errorDialog = inject(ErrorDialogService);
  private clientService = inject(ClientService);
  readonly detail = input.required<TaskDetail>();
  readonly isHealthIncident = computed(() => this.detail().info.creationSource === 'environment-health' && this.detail().info.id.startsWith('health-'));
  readonly defaultThinkingLevel = computed(() =>
    this.clientService.resolve(this.detail().info.ownerClientId).defaultThinkingLevel ?? null);
  readonly watchPaths = input<WatchPathEntry[]>([]);
  /** The pane the route names for this task; null opens the lane's default pane (AGT-5021). */
  readonly routePane = input<TaskDetailPane | null>(null);
  /** The tab inside a pane the route or the last tab choice asks for. */
  readonly routeDetailTab = input<PromptPaneTabId | null>(null);
  /** Pager, lane choice and triage cluster of the task header, derived by the Studio shell. */
  readonly toolbar = input<TaskToolbar | null>(null);
  /** True while the update-service is mid-update; disables triage actions. */
  readonly mutationsBlocked = input(false);
  readonly mobilePrimary = input<MobileLanePrimary | null>(null);
  readonly mobilePrimaryRequest = output<void>();
  readonly back = output<void>();
  readonly fileSaved = output<void>();
  /** Forwarded from the prompt-pane Evidence tab into the existing job
   *  service mutation endpoint; the protocol pane no longer hosts the
   *  panel after the user moved Evidence into the left-pane tab. */
  onEvidenceAcknowledge(payload: { entry: ReviewEvidenceEntry; acknowledged: boolean }): void {
    const job = this.detail().info;
    this.jobService
      .acknowledgeReviewEvidence(job.id, payload.entry.id, payload.acknowledged, job.watchPath)
      .subscribe({
        next: () => this.fileSaved.emit(),
        error: () => {
          /* the panel's own busy state clears on next reviewEvidence emission */
        },
      });
  }
  onEvidenceCreateFollowup(entry: ReviewEvidenceEntry): void {
    const job = this.detail().info;
    this.jobService.createReviewEvidenceFollowup(job.id, entry.id, {}, job.watchPath).subscribe({
      next: () => this.fileSaved.emit(),
      error: () => {
        /* surfaced by the panel's own error toast */
      },
    });
  }
  readonly projectChanged = output<string>();
  /** Lane-move requested via the triage panel. Parent runs the API call so
   *  it can advance to the next peer on success. */
  readonly triageMoveRequested = output<{ targetState: string; actionId: string; reissueInstructions?: { findings: string[]; note: string }; operatorOverride?: boolean; reason?: string }>();
  /** "Move to top" via the triage panel. */
  readonly triageMoveToTopRequested = output<{ actionId: string }>();
  /** "Delete" via the triage panel (already destructive-confirmed inside). */
  readonly triageDeleteRequested = output<{ actionId: string }>();
  /** "Run now" — start the CLI for a 2-ready job. Parent has runner state. */
  readonly triageStartRequested = output<{ actionId: string }>();
  readonly triageExclusiveRequested = output<boolean>(); // AGT-5029: run alone (true) or in parallel again
  /** Walk to the next peer in the current lane (j / ↓ / → / Next button). */
  readonly nextInLaneRequested = output<void>();
  /** Walk to the previous peer in the current lane (k / ↑ / ← / Prev button). */
  readonly prevInLaneRequested = output<void>();
  readonly detailTabChange = output<PromptPaneTabId>();
  /** The pane chosen from the pane tabs, a summary tile or another pane. */
  readonly paneChange = output<TaskDetailPane>();
  /** Header controls whose decisions the Studio shell owns. */
  readonly laneSelectChange = output<Event>();
  readonly triagePrimaryRequested = output<void>();
  readonly triagePrimaryShortcut = output<void>();
  readonly triageMenuItemRequested = output<MenuItemClickEvent>();
  readonly jobSelection = inject(TaskSelectionService);
  readonly editingPrompt = signal(false);
  // The shown pane and cross-pane requests (AGT-5021), provided locally.
  readonly layout = inject(LayoutPanesService);

  /**
   * The pane chosen for the open task: the routed pane, replaced by a pane
   * tab, tile or cross-pane request. A switch to another task or a new route
   * pane starts again from the route.
   */
  private readonly paneSource = computed(() => `${this.detail().info.taskKey}\u0000${this.routePane() ?? ''}`);
  private readonly chosenPane = linkedSignal<string, TaskDetailPane | null>({
    source: this.paneSource,
    computation: () => untracked(this.routePane),
  });
  readonly availablePanes = computed(() => availableTaskPanes(this.detail().info));
  /** Without a chosen pane the lane decides: Concept, Runs, Review or Brief. */
  readonly activePane = computed(() => resolveTaskPane(this.chosenPane(), this.detail()));
  readonly paneTabs = computed(() =>
    buildTaskPaneTabs(this.availablePanes(), { running: this.effectiveRunActive(), commits: this.gitCommitCount() }));
  readonly resultExpanded = linkedSignal({
    source: this.paneSource,
    computation: () => untracked(this.routePane) === 'result',
  });
  readonly briefTabs = subTabsOfPane('brief');
  readonly reviewTabs = subTabsOfPane('review');
  readonly runTabs = subTabsOfPane('runs');
  readonly conceptTabs = subTabsOfPane('concept');
  /** Brief, Concept, Runs and Review show the prompt pane with their tabs. */
  readonly promptTabIds = computed(() => subTabsOfPane(this.activePane()));
  /** Runs shows the live Activity beside its tabs; Result shows the run's result. */
  readonly inspectorTab = computed(() =>
    this.activePane() === 'runs' ? 'activity' as const : this.activePane() === 'result' ? 'protocol' as const : null);
  private readonly syncLayoutPane = effect(() => {
    this.layout.activePane.set(this.activePane());
    this.layout.pageGitVisible.set(!this.phone() && !!this.gitPane());
  });
  private readonly pageEvidence = effect(onCleanup => {
    if (this.phone() || this.isHealthIncident()) return;
    untracked(() => this.jobSelection.setPageEvidenceVisible(true));
    onCleanup(() => this.jobSelection.setPageEvidenceVisible(false));
  });
  private readonly routedSection = effect(() => {
    this.paneSource();
    if (this.phone() || this.isHealthIncident()) return;
    const pane = this.routePane();
    if (pane && !untracked(this.availablePanes).includes(pane)) return;
    const section = pane === 'runs' && untracked(this.routeDetailTab) === 'timeline' ? 'pipeline' : pane;
    this.focusSection(section);
  });
  private readonly paneRequests = effect(() => {
    const requested = this.layout.requestedPane();
    if (!requested) return;
    this.layout.requestedPane.set(null);
    untracked(() => this.selectPane(requested));
  });

  selectPane(pane: TaskDetailPane, section: TaskDetailPane | 'pipeline' = pane): void {
    if (!this.availablePanes().includes(pane)) return;
    this.chosenPane.set(pane);
    if (pane === 'result') this.resultExpanded.set(true);
    if (this.phone()) this.paneChange.emit(pane);
    else this.focusSection(section);
  }

  private focusSection(section: TaskDetailPane | 'pipeline' | null): void {
    this.sectionRender?.destroy();
    this.sectionRender = afterNextRender({ write: () => {
      const root = this.host.nativeElement;
      if (!section) {
        const page = root.querySelector<HTMLElement>('.detail');
        if (page) page.scrollTop = 0;
        return;
      }
      const target = root.querySelector<HTMLElement>(`[data-task-section="${section}"]`);
      target?.focus({ preventScroll: true });
      target?.scrollIntoView({ block: 'start', inline: 'nearest' });
    } }, { injector: this.injector });
  }

  private sectionRender: ReturnType<typeof afterNextRender> | undefined;

  onDetailSubTab(tab: PromptPaneTabId): void {
    if (this.phone()) this.detailTabChange.emit(tab);
    else this.jobSelection.loadResourcesForTab(tab);
  }

  onPaneTab(id: string): void {
    if (isTaskDetailPane(id)) this.selectPane(id);
  }
  /**
   * True when the open card is an escalation the operator must decide on, gating
   * the prominent escalation summary panel. Mirrors the board's human-decision
   * semantics (`buildHumanReviewBadge`): a card in the dedicated `5e-escalated`
   * lane always qualifies, and an escalate-verdict card *parked in* 5-human-review
   * qualifies too (the AGT-1994 case, where everything was merged but the
   * escalation still blocked the delivery). Auto-review escalate verdicts are
   * mid-decision and excluded until the card reaches a human-decision lane.
   */
  readonly isEscalated = computed(() => {
    const info = this.detail().info;
    if (info.state === TaskState.Escalated) return true;
    return info.state === TaskState.HumanReview && info.orchestratorVerdict === 'escalate';
  });
  readonly gitCommitCount = computed(() => gitCommitCount(this.detail().info));
  // Live Claude session telemetry — owned by ClaudeSessionPollService
  // (5 s poll, started/stopped in response to detail() changes).
  private readonly claudePoll = inject(ClaudeSessionPollService);
  readonly claudeSession = this.claudePoll.session;
  readonly claudeRateLimit = this.claudePoll.rateLimit;

  // Per-job session-event log — drives the "session continued / lost"
  // chip in the protocol pane header. Polled at a slower 10 s cadence
  // because events only flip on start/continue/recovery, not per turn.
  private readonly sessionEventsPoll = inject(SessionEventsPollService);

  // Per-job run timeline (CLI invocations between user inputs). Drives
  // the run-list view in the protocol pane and the per-run commits
  // drill-down. Polled at 5 s; the activity log poll is the source of
  // sub-second tail updates.
  private readonly runTimelinePoll = inject(RunTimelinePollService);
  readonly refinements = computed(() => this.runTimelinePoll.timeline()?.refinements ?? []);

  // Git view state lives in GitPaneService (provided locally on this
  // component). Facades below keep the existing call sites unchanged.
  private readonly git = inject(GitPaneService);
  readonly gitStatus = this.git.status;
  readonly gitLoading = this.git.loading;
  readonly selectedDiffPath = this.git.selectedDiffPath;
  readonly gitDiffText = this.git.diffText;
  readonly commitMessage = this.git.commitMessage;
  readonly committing = this.git.committing;
  readonly generatingMsg = this.git.generatingMsg;
  /** Live-derived landed position of the task's work; null while unknown/loading. */
  readonly landedState = computed(() => this.git.provenance()?.landedState ?? null);
  /**
   * True while the graph-derived git provenance for the open job has not settled
   * yet. Gates the detail-header's git-dependent acceptance primary so it cannot
   * fire (or show a guessed "Merge into Develop" label) before the branch/merge
   * truth is known (AGT-2006). Flips to `false` atomically with `landedState`
   * resolving, so the button switches directly. A hidden git pane defers the
   * request (AGT-3625); only an in-flight request counts (AGT-3621).
   */
  readonly gitInfoLoading = computed(() => this.git.provenanceLoading() && !this.git.provenanceLoaded());
  readonly commitActionsAvailable = computed(() => {
    const status = this.git.status();
    return this.git.viewMode() === 'worktree'
      && this.isActiveJob()
      && !!status?.isRepo
      && !status.error
      && status.files.length > 0;
  });
  private readonly cliPoll = inject(CliOutputPollService);
  readonly cliOutput = this.cliPoll.output;
  readonly isRunning = this.cliPoll.isRunning;
  /** AGT-2378: `detail()` is fetched once on open, so its runtime overlay ages
   *  out; read run liveness through the live board entry instead. The board
   *  entry only wins when it is at least as fresh, so a lane move applied here
   *  is not undone by a board push that predates it — see `freshestRunInfo`. */
  readonly liveRunInfo = computed(() =>
    freshestRunInfo(this.detail().info, this.jobService.jobs()));
  /** Includes pipeline pre-steps, between-step ownership, and remote runs (the
   *  CLI output poll only ever sees locally spawned processes). */
  readonly effectiveRunActive = computed(() =>
    this.isRunning() || isTaskRunActive(this.liveRunInfo()));
  readonly startedAt = this.cliPoll.startedAt;
  readonly elapsedTime = this.cliPoll.elapsedTime;
  readonly errorMsg = signal<string | null>(null);
  readonly starting = signal(false);
  readonly continuing = signal(false);
  readonly regeneratingSummary = signal(false);
  private regenPollTimer: ReturnType<typeof setInterval> | null = null;
  private regenStartedAt = 0;
  readonly followupPrompt = signal('');
  readonly queuedFollowUp = signal(false);
  readonly savedFollowUp = signal(false);
  readonly chatError = signal<string | null>(null);
  readonly modelDraft = signal('');
  readonly thinkingLevelDraft = signal<string | null>(null);
  readonly availableModels = signal<CliModelInfo[]>([]);
  readonly cliTypes = CLI_TYPES;
  readonly cliTypeDraft = signal<CliType>('claude');

  modelMultiplier(id: string | null | undefined): number | null {
    if (!id) return null;
    return this.availableModels().find((m) => m.id === id)?.multiplier ?? null;
  }

  formatMultiplier(mult: number | null): string {
    return formatMultiplier(mult);
  }
  readonly showCliConfig = signal(false);
  readonly cliStatus = signal<CliSettings | null>(null);
  readonly cliPathDraft = signal('');
  readonly cliTestResult = signal<CliSettings | null>(null);
  readonly cliTesting = signal(false);
  readonly showLogOverlay = signal(false);
  readonly reviewAttemptFocus = signal<string | null>(null);
  /** The deck with model, thinking level and worktree starts closed (Increment 3). */
  readonly deckOpen = signal(false);
  /** Below 600 px the Changes pane stacks its file tree above the diff. */
  readonly tokenDraft = signal('');
  readonly showToken = signal(false);
  readonly tokenSaving = signal(false);
  /** Stable id of the triage button currently in flight (null when idle). */
  readonly triageActingId = signal<string | null>(null);

  /**
   * Run or Stop beside the lane's primary action, when the primary is not
   * already that action: Stop while a run is live, Run for a Ready or In
   * Progress card without one. It starts with the deck's model.
   */
  readonly runControl = computed<TaskRunControl | null>(() => {
    const primary = this.toolbar()?.triage.primaryId ?? null;
    if (this.effectiveRunActive()) return primary === 'stop-run' ? null : { kind: 'stop', busy: false, disabledReason: null };
    if (!this.canStartJob() || primary === 'run-now') return null;
    return { kind: 'run', busy: this.starting(), disabledReason: this.startDisabledReason() };
  });

  @ViewChild(EscalationSummaryComponent) private escalationSummaryRef?: EscalationSummaryComponent;

  // Wall-clock tick used by relative-time formatters (e.g. formatResetIn).
  // Sourced from NowTickService — keeps the formatter stable within one
  // change-detection cycle and avoids the NG0100 minute-boundary trap.
  private readonly nowTick = inject(NowTickService).now;

  promptDraftValue = '';
  private lastCliConfigRequest = 0;
  private currentJobKey: string | null = null;
  private outputRead: Subscription | undefined;
  private outputLoadedFor: string | null = null;
  // Tracks which failed execution we've already surfaced as a modal so that
  // re-opening the detail view (or the 2s board refresh re-emitting the same
  // failed snapshot) does not re-pop the dialog. Keyed by `${taskKey}|${startedAt}`.
  private lastShownFailureKey: string | null = null;
  private readonly notificationService = inject(NotificationService);

  constructor() {
    // Load the initial catalog for whatever CLI the current job uses; the effect below
    // will re-trigger this when the user switches CLIs.
    this.loadModelCatalog('claude');
    // Register the detail view as the bottom of the modal stack while it is
    // mounted. Any modal opened on top of it (Add Task, error dialog, verbose
    // debug, confirm-dialog) registers later and therefore wins Escape first.
    // When no modal is on top, Escape closes the detail view itself — except
    // while an inline title/prompt edit or one of the local sub-overlays
    // (log overlay, CLI config) is active; those have their own Escape
    // affordances (template `(keydown.escape)` on the input) and would feel
    // broken if a single Escape jumped past them and closed the panel.
    inject(ModalStackService).pushUntilDestroyed(
      'task-detail',
      () => {
        // Decline (return false) while an inline title/prompt edit or a
        // local sub-overlay is active. The original template binding
        // `(keydown.escape)` on the title input then runs and cancels
        // the edit; closing the whole panel would feel broken.
        if (this.editingPrompt()) return false;
        if (this.notificationService.dismissNewestPersistent()) return true; // AGT-3830: close a sticky notice before the card under it.
        if (this.showLogOverlay()) {
          this.showLogOverlay.set(false);
          return true;
        }
        if (this.showCliConfig()) {
          this.showCliConfig.set(false);
          return true;
        }
        this.back.emit();
        return true;
      },
      inject(DestroyRef),
    );
  }

  private loadModelCatalog(cliType: CliType) {
    // ADR-0046: synchronous cache hit when the boot-time hydration has
    // already happened (the common case). Falls through to a real fetch
    // on first boot or after an explicit invalidation.
    if (this.catalogStore.hasFresh(cliType)) {
      const models = [...this.catalogStore.modelsFor(cliType)];
      this.availableModels.set(models);
      if (!this.modelDraft()) {
        const def = models.find((m) => m.isDefault && m.available !== false);
        if (def) this.modelDraft.set(def.id);
      }
      return;
    }
    this.catalogStore.ensure(cliType).subscribe({
      next: (models) => {
        const list = [...models];
        this.availableModels.set(list);
        if (!this.modelDraft()) {
          const def = list.find((m) => m.isDefault && m.available !== false);
          if (def) this.modelDraft.set(def.id);
        }
      },
      error: () => {
        this.availableModels.set([]);
      },
    });
  }

  private detailEffect = effect(() => {
    const d = this.detail();
    const isJobSwitch = this.currentJobKey !== d.info.taskKey;
    this.currentJobKey = d.info.taskKey;
    // Keep GitPaneService in sync with the open job; resets internal
    // state on actual job changes, no-ops on same-job refreshes.
    this.git.setJob(d.info, this.layout.gitVisible() && d.info.mode !== 'concept');

    if (isJobSwitch) {
      this.outputRead?.unsubscribe();
      this.outputLoadedFor = null;
      this.screenshotsPoll.prepareTask(d.info.taskKey);
      this.artifactsService.prepareTask(d.info.taskKey);
      this.reviewAttemptFocus.set(null);
      this.errorMsg.set(null);
      this.modelDraft.set(d.info.model || (this.availableModels().find((m) => m.isDefault && m.available !== false)?.id ?? ''));
      this.thinkingLevelDraft.set(d.info.thinkingLevel ?? null);
      const nextCliType = (d.info.cliType ?? 'claude') as CliType;
      if (nextCliType !== this.cliTypeDraft()) {
        this.cliTypeDraft.set(nextCliType);
        this.loadModelCatalog(nextCliType);
      }
      // Reset job-scoped UI state only when switching to a different job —
      // refreshes for the same job (e.g. execution status changes) must
      // preserve the live CLI output and view state.
      this.showLogOverlay.set(false);
      this.showCliConfig.set(false);
      this.cliTestResult.set(null);
      this.editingPrompt.set(false);
      this.followupPrompt.set('');
      this.queuedFollowUp.set(false);
      this.sendSequence++;
      this.continuing.set(false);
      this.savedFollowUp.set(false);
      this.chatError.set(null);
      this.cliPoll.resetForJobSwitch();
      this.lastShownFailureKey = null;
    }

    // A card without a chosen pane follows its lane: Runs while it runs,
    // Result once a summary lands (defaultTaskPane in task-panes.model.ts).

    // Manual-regenerate poll lifecycle: once the backend flips out of
    // "generating", stop hammering the detail endpoint.
    if (this.regeneratingSummary() && d.summaryState?.status !== 'generating') {
      // Honour the small grace window (the very first request response usually
      // lands before the in-process state has flipped to "generating").
      if (Date.now() - this.regenStartedAt > 1500) {
        this.stopRegenPolling();
      }
    }

    this.cliPoll.setJob({ id: d.info.id, watchPath: d.info.watchPath });
    this.applyExecutionState(d.info.execution);
    if (d.info.execution?.status === 'running') {
      this.queuedFollowUp.set(false);
      this.savedFollowUp.set(false);
    }

    // The endpoint returns the live buffer while a process is active and falls
    // back to logs/cli-output.log for completed tasks.
    if (d.info.execution?.status === 'running' && !this.cliPoll.isPolling()) {
      this.cliPoll.startPolling();
    }
    if (!untracked(this.phone) || untracked(this.activePane) === 'runs' || !d.statusMarkdown) this.loadOutputOnce();
  });

  /** Reads the task's CLI output once per task, for Activity and the outcome verdict. */
  private loadOutputOnce(): void {
    const info = this.detail().info;
    if (this.outputLoadedFor === info.taskKey || !this.cliPoll.canReadOutput()) return;
    this.outputLoadedFor = info.taskKey;
    this.outputRead = this.jobService.getJobOutput(info.id, info.watchPath).subscribe({
      next: (output) => this.cliPoll.hydrateOutput(output, info.execution?.startedAt ?? null),
      error: (err) => {
        this.outputLoadedFor = null;
        if (err.status === 0) this.showError(err);
      },
    });
  }

  private readonly evidenceRoute = inject(EvidenceRouteFocusService);
  private readonly routedRun = computed(() => this.evidenceRoute.task(this.detail().info, 'run'));
  private readonly evidenceRouteEffect = effect(() => {
    const run = this.routedRun();
    if (run) untracked(() => this.openReviewAttempt(run));
  });
  /** A pipeline step link focuses its row in the Runs pane's Pipeline. */
  private readonly routedStep = computed(() => this.evidenceRoute.task(this.detail().info, 'step'));
  private readonly stepRouteEffect = effect(() => {
    if (this.routedStep()) untracked(() => this.selectPane('runs', 'pipeline'));
  });

  /** Opening Runs reads the CLI output the Activity transcript shows. */
  private readonly runsOutputEffect = effect(() => {
    if (this.activePane() !== 'runs') return;
    untracked(() => this.loadOutputOnce());
  });

  private cliConfigEffect = effect(() => {
    const requestId = this.errorDialog.cliConfigRequest();
    if (requestId === 0 || requestId === this.lastCliConfigRequest) {
      return;
    }

    this.lastCliConfigRequest = requestId;
    this.openCliConfig();
  });
  /** The first look at Changes reads the Git status at once, as the Git toggle did. */
  private readonly gitFirstShowEffect = effect(() => {
    if (this.layout.gitVisible() && !untracked(this.gitStatus)) untracked(() => this.refreshGit());
  });
  private gitAutoRefreshEffect = effect(() => {
    // Only the active task's detail view shows the working tree; polling
    // git status on a non-active task would just churn for nothing and
    // would also pull working-tree state for a task that, by the
    // worktree-isolation rule, doesn't get to render that data.
    if (this.layout.gitVisible() && this.isActiveJob()) {
      this.git.startAutoRefresh();
    } else {
      this.git.stopAutoRefresh();
    }
  });

  ngOnDestroy() {
    this.sectionRender?.destroy();
    this.sendSequence++;
    this.outputRead?.unsubscribe();
    this.detailEffect.destroy();
    this.cliConfigEffect.destroy();
    this.gitAutoRefreshEffect.destroy();
    this.cliPoll.stop();
    this.claudePoll.stop();
    this.stopRegenPolling();
  }

  /**
   * Re-run the Haiku summary for the current job. The backend writes status.md
   * and flips summaryState through generating → ready/failed; we poll detail
   * every 2 s (via fileSaved → parent re-fetch) so the UI follows the
   * transition. The detailEffect stops the timer once the status leaves
   * "generating".
   */
  regenerateProtocol(): void {
    if (this.regeneratingSummary()) return;
    const { id, watchPath } = this.detail().info;
    this.regeneratingSummary.set(true);
    this.regenStartedAt = Date.now();
    this.jobService.regenerateSummary(id, watchPath).subscribe({
      next: () => {
        // Immediate refresh — status flips to "generating" so the spinner shows.
        this.fileSaved.emit();
        this.startRegenPolling();
      },
      error: (err) => {
        this.stopRegenPolling();
        this.showError(err);
      },
    });
  }

  private startRegenPolling(): void {
    this.stopRegenPolling(false);
    this.regenPollTimer = setInterval(() => {
      // Hard cap: Haiku itself times out at 90 s; give a bit of slack for
      // process spawn + status file flush.
      if (Date.now() - this.regenStartedAt > 120_000) {
        this.stopRegenPolling();
        return;
      }
      this.fileSaved.emit();
    }, 2000);
  }

  private stopRegenPolling(clearFlag = true): void {
    if (this.regenPollTimer != null) {
      clearInterval(this.regenPollTimer);
      this.regenPollTimer = null;
    }
    if (clearFlag) this.regeneratingSummary.set(false);
  }

  private readonly claudeSessionEffect = effect(() => {
    this.claudePoll.syncTo(this.detail()?.info ?? null);
  });

  private readonly sessionEventsEffect = effect(() => {
    this.sessionEventsPoll.syncTo(this.detail()?.info ?? null);
  });

  private readonly runTimelineEffect = effect(() => {
    this.runTimelinePoll.syncTo(this.detail()?.info ?? null);
  });

  // Clear the previous task's event ledger on navigation. The Timeline tab or
  // escalation summary starts the first read when displayed.
  private readonly taskTimelinePoll = inject(TaskTimelinePollService);
  private readonly taskTimelineEffect = effect(() =>
    this.taskTimelinePoll.prepareTask(this.detail()?.info.taskKey ?? null));

  private readonly agentWorkSummaryPoll = inject(AgentWorkSummaryPollService);
  private readonly agentWorkSummaryEffect = effect(() => {
    this.agentWorkSummaryPoll.syncTo(this.detail()?.info ?? null);
  });

  // Activity owns the plan's first read; return visits reuse its snapshot.
  private readonly planPoll = inject(PlanPollService);
  private readonly planEffect = effect(() => {
    const info = this.detail()?.info ?? null;
    this.planPoll.prepareTask(info?.taskKey ?? null);
    if (!this.phone() || this.activePane() === 'runs') this.planPoll.syncTo(info);
  });

  private readonly taskPipelinePoll = inject(TaskPipelinePollService);
  readonly pipeline = this.taskPipelinePoll.pipeline;
  readonly runDuration = computed(() => {
    if (this.effectiveRunActive() && this.elapsedTime()) return this.elapsedTime();
    const execution = this.pipeline()?.execution;
    const duration = Date.parse(execution?.completedAt ?? '') - Date.parse(execution?.startedAt ?? '');
    if (duration > 0) return formatStepDuration(duration);
    const seconds = this.detail().info.execution?.durationSeconds;
    return seconds && seconds > 0 ? formatStepDuration(seconds * 1000) : null;
  });
  private readonly reportFromFile = signal<PromptEnrichmentReport | null>(null);
  private readonly enrichmentReceipt = computed(() => {
    const execution = this.pipeline()?.execution;
    if (execution?.jobId !== this.detail().info.id) return null;
    const step = execution.steps.find(entry => entry.stepId === 'pre-prompt-enrichment' && entry.status === 'passed');
    return step ? step.completedAt ?? execution.startedAt : null;
  });
  private readonly pinTask = computed(() => this.detail().info.taskKey);
  private readonly readVersionPins = effect(onCleanup => {
    this.pinTask();
    const { info, enrichmentReport } = untracked(this.detail);
    const receipt = this.enrichmentReceipt();
    this.reportFromFile.set(null);
    if (this.phone() || this.isHealthIncident() || enrichmentReport || !receipt) return;
    const request = this.jobService.readTaskFile(info.id, 'enrichment-report.json', info.watchPath, 'workspace')
      .subscribe({
        next: content => {
          try {
            this.reportFromFile.set(JSON.parse(content) as PromptEnrichmentReport);
          } catch {
            // A card can predate the versioned report schema.
          }
        },
        error: () => { /* An older run may have no report file. */ },
      });
    onCleanup(() => request.unsubscribe());
  });
  readonly versionPins = computed(() => {
    const report = this.detail().enrichmentReport ?? this.reportFromFile();
    const rules = Array.isArray(report?.ruleBlocks) ? report.ruleBlocks : [];
    return rules.flatMap(rule => rule?.decision === 'included' && rule.version
      ? [{ id: rule.id, version: rule.version, sourcePath: rule.sourcePath }] : []);
  });
  private readonly taskPipelineEffect = effect(() => {
    this.taskPipelinePoll.syncTo(this.detail()?.info ?? null);
  });
  readonly statusIsSuperseded = computed<boolean>(() => {
    const generation = this.detail().statusGeneration;
    const execution = this.taskPipelinePoll.pipeline()?.execution;
    const currentAttempt = execution?.attempt;
    if (currentAttempt == null) return false;
    if (generation?.runIndex != null) return generation.runIndex < currentAttempt;
    return currentAttempt > 1
      && execution?.completedAt == null
      && !!this.detail().statusMarkdown?.trim();
  });
  readonly runOutcomePresentation = computed(() => deriveProtocolVerdict({
    isRunning: this.effectiveRunActive(),
    summaryStatus: this.detail().summaryState?.status ?? 'none',
    statusMarkdown: this.detail().statusMarkdown,
    outcomeIssue: this.detail().info.outcomeIssue,
    hasActivity: this.cliOutput().length > 0,
    laneState: this.detail().info.state,
    orchestratorVerdict: this.detail().info.orchestratorVerdict, ...authoritativeDeliveryFacts(this.detail().info),
    statusSuperseded: this.statusIsSuperseded(),
    execution: this.detail().info.execution,
    pipelineExecution: this.taskPipelinePoll.pipeline()?.execution ?? null,
    activityOutcome: classifyLatestActivityOutcome(this.cliOutput()),
  }));

  readonly screenshotsPoll = inject(ScreenshotsPollService);
  readonly screenshots = this.screenshotsPoll.screenshots;
  private readonly screenshotsEffect = effect(() => {
    if ((!this.phone() && !this.isHealthIncident()) || this.routeDetailTab() === 'evidence') this.screenshotsPoll.syncTo(this.detail()?.info ?? null);
  });

  readonly artifactsService = inject(TaskArtifactsService);
  readonly artifacts = this.artifactsService.artifacts;
  private readonly artifactsEffect = effect(() => {
    if ((!this.phone() && !this.isHealthIncident()) || this.routeDetailTab() === 'description') this.artifactsService.syncTo(this.detail()?.info ?? null);
  });

  canStartJob(): boolean {
    const state = this.detail().info.state;
    return (state === TaskState.Ready || state === TaskState.Progress) && !this.effectiveRunActive();
  }

  /**
   * When the Start button is shown but should not actually fire, return a
   * short reason for the tooltip and disabled state. Today's case: another
   * job in the same project is already running on a CLI - the backend
   * rejects starts in this state, so disabling the button before the click
   * keeps the user from chasing a 4xx round-trip and explains why.
   */
  startDisabledReason = computed<string | null>(() => {
    const info = this.detail()?.info;
    if (!info) return null;
    const blocked = decisionBlockReason(decisionBlockers(info));
    if (blocked) return blocked;
    const status = this.jobService.runnerStatus();
    const project = status?.projects?.[info.projectName];
    if (!project) return null;
    const activeId = project.activeJobId;
    if (!activeId || activeId === info.id) return null;
    return `Project "${info.projectName}" is already running ${activeId}. Stop the active run first or wait for it to finish.`;
  });

  /**
   * Whether the displayed task is the runner's currently-active job for
   * its project. Drives the worktree-isolation rule: working-tree info
   * (live `git status`, the "Accepted task work uncommitted" hygiene
   * warning) is only shown on the active task. Non-active tasks see only
   * their committed evidence; their detail view never speaks for changes
   * that belong to whichever task the agent is currently editing.
   */
  readonly isActiveJob = computed<boolean>(() => {
    const info = this.detail()?.info;
    if (!info) return false;
    const status = this.jobService.runnerStatus();
    const project = status?.projects?.[info.projectName];
    return project?.activeJobId === info.id;
  });

  readonly showQueuedFollowUp = computed<boolean>(() => {
    if (this.isRunning() || isTerminalTaskState(this.detail().info.state)) return false;
    return this.queuedFollowUp() || !!this.detail().info.pendingIntent;
  });

  /**
   * A saved follow-up sits on the card and no run has consumed it yet. Shown as
   * one quiet line so an operator can tell "the steer is waiting" from "the
   * steer is gone" without opening the job folder (AGT-2747).
   */
  readonly showPendingFollowUp = computed<boolean>(() => {
    if (this.isRunning() || isTerminalTaskState(this.detail().info.state)) return false;
    return this.savedFollowUp() || !!this.detail().info.pendingIntent;
  });

  startJob(): void {
    this.errorMsg.set(null);
    this.starting.set(true);
    const model = this.modelDraft().trim() || undefined;
    const thinkingLevel = this.thinkingLevelDraft() ?? undefined;
    this.jobService.startJob(this.detail().info.id, this.detail().info.watchPath, model, undefined, thinkingLevel).subscribe({
      next: (resp) => {
        this.starting.set(false);
        if (resp.status === 'started' && resp.execution) {
          this.cliPoll.beginRun(new Date(resp.execution.startedAt));
          this.sessionEventsPoll.refresh();
        }
        // status === 'queued': no modal, no error. The orchestrator's
        // [queued] meta line lands in the activity log on the next poll
        // tick. The job's pendingIntent badge will appear on the card.
      },
      error: (err) => {
        this.starting.set(false);
        this.showError(err);
      },
    });
  }

  stopJob(): void {
    this.errorMsg.set(null);
    this.jobService.stopJob(this.detail().info.id, this.detail().info.watchPath).subscribe({
      next: () => this.cliPoll.stop(),
      error: (err) => this.showError(err),
    });
  }

  private sendSequence = 0;

  private continueJob(info: TaskDetail['info'], prompt: string, sendId: number): void {
    this.jobService.continueJob(info.id, prompt, info.watchPath, undefined, undefined, undefined, 'continue')
      .subscribe({
        next: (resp) => {
          if (sendId !== this.sendSequence) return;
          this.continuing.set(false);
          this.followupPrompt.set('');
          this.cliPoll.appendOptimisticUserMessage(prompt);
          if (resp.status === 'started' && resp.execution) {
            this.queuedFollowUp.set(false);
            this.savedFollowUp.set(false);
            this.cliPoll.beginContinuation(new Date(resp.execution.startedAt));
            this.sessionEventsPoll.refresh();
          } else if (resp.status === 'queued') {
            this.queuedFollowUp.set(true);
          } else if (resp.status === 'saved') {
            this.savedFollowUp.set(true);
          }
        },
        error: (err) => {
          if (sendId !== this.sendSequence) return;
          this.continuing.set(false);
          this.chatError.set(this.showError(err));
        },
      });
  }

  canSendChat(): boolean {
    return !this.mutationsBlocked() && !this.continuing() && !!this.followupPrompt().trim();
  }

  chatSendLabel(): string {
    return this.continuing() ? 'Sending…' : 'Send';
  }

  sendChatMessage(): void {
    if (!this.canSendChat()) return;
    const sendId = ++this.sendSequence;
    const prompt = this.followupPrompt().trim();
    const info = this.detail().info;
    this.errorMsg.set(null);
    this.chatError.set(null);
    this.continuing.set(true);
    if (!this.isRunning()) {
      this.continueJob(info, prompt, sendId);
      return;
    }

    // The stop reason distinguishes a steer from a failed run.
    this.jobService.stopJob(info.id, info.watchPath, 'followup').subscribe({
      next: () => {
        if (sendId === this.sendSequence) this.cliPoll.stop();
        this.continueJob(info, prompt, sendId);
      },
      error: (err) => {
        if (sendId !== this.sendSequence) return;
        this.continuing.set(false);
        this.chatError.set(this.showError(err));
      },
    });
  }

  /**
   * Atomic CLI + model commit from the unified selector. The picker
   * collects both fields locally; this handler sequences the two PUT calls
   * (cli-type, then model) and updates the local draft signals optimistically.
   * `model` of '' clears back to the CLI default. The two backend endpoints
   * are independent, but ordering matters: cli-type first ensures the
   * subsequent model PUT validates against the new CLI's catalog.
   *
   * ADR-0046 (Optimistic-UI). The badge re-renders from `cliTypeDraft` /
   * `modelDraft` synchronously here, before either PUT reaches the wire.
   * On a non-network error the previous values are restored and the user
   * gets a clear toast via `showError`; on a network failure the parent's
   * refresh-on-fileSaved path heals the UI back to the on-disk state.
   */
  onAgentConfigCommit(change: { cliType: CliType; model: string; thinkingLevel: string | null }): void {
    const info = this.detail().info;
    const previousCli = this.cliTypeDraft();
    const previousModel = this.modelDraft();
    const previousThinkingLevel = this.thinkingLevelDraft();
    const previousCatalog = this.availableModels();
    const currentCli = previousCli;
    const currentModel = (info.model ?? '').trim();
    const currentThinkingLevel = info.thinkingLevel ?? null;
    const cliChanged = change.cliType !== currentCli;
    const modelChanged = change.model !== currentModel;
    const thinkingChanged = change.thinkingLevel !== currentThinkingLevel;
    if (!cliChanged && !modelChanged && !thinkingChanged) return;

    // Optimistic local update so the badge re-renders instantly without
    // waiting for the parent's detail re-fetch.
    if (cliChanged) {
      this.cliTypeDraft.set(change.cliType);
      // Refresh the visible catalog to match the new CLI so the legacy
      // commandbar dropdown does not show stale options between PUT and
      // detail-refetch. Reads through CliCatalogStore (ADR-0046) so the
      // cache hit is synchronous when the catalog was already hydrated.
      this.loadModelCatalog(change.cliType);
    }
    this.modelDraft.set(change.model);
    this.thinkingLevelDraft.set(change.thinkingLevel);

    const revert = () => {
      this.cliTypeDraft.set(previousCli);
      this.modelDraft.set(previousModel);
      this.thinkingLevelDraft.set(previousThinkingLevel);
      this.availableModels.set(previousCatalog);
    };

    const modelPut = () => {
      this.jobService
        .setJobModel(
          info.id,
          change.model === '' ? null : change.model,
          info.watchPath,
          info.pinMode ?? 'preference',
        )
        .subscribe({
          next: () => {
            if (thinkingChanged) thinkingPut();
            else this.fileSaved.emit();
          },
          error: (err) => {
            revert();
            this.showError(err);
          },
        });
    };

    const thinkingPut = () => {
      this.jobService
        .setJobThinkingLevel(info.id, change.thinkingLevel, info.watchPath, info.pinMode ?? 'preference')
        .subscribe({
          next: () => this.fileSaved.emit(),
          error: (err) => {
            revert();
            this.showError(err);
          },
        });
    };

    if (cliChanged) {
      this.jobService
        .setJobCliType(info.id, change.cliType, info.watchPath, undefined, info.pinMode ?? 'preference')
        .subscribe({
          next: () => {
            if (modelChanged) modelPut();
            else if (thinkingChanged) thinkingPut();
            else this.fileSaved.emit();
          },
          error: (err) => {
            revert();
            this.showError(err);
          },
        });
      return;
    }

    if (modelChanged) modelPut();
    else if (thinkingChanged) thinkingPut();
  }

  protected showError(err: unknown): string {
    const detail = err as { status?: number; statusText?: string; message?: string; error?: unknown };
    const bodyError =
      typeof detail.error === 'object' && detail.error !== null && 'error' in detail.error
        ? (detail.error as { error?: unknown }).error
        : detail.error;
    const message =
      detail.status === 0
        ? 'Backend not reachable — is the API running on localhost:5030?'
        : (typeof bodyError === 'string' && bodyError.trim()) ||
          `Request failed (${detail.status || 'unknown'}): ${detail.statusText || detail.message || 'Unknown error'}`;
    this.errorMsg.set(message);
    this.errorDialog.show(err, {
      title: 'Task action failed',
      fallbackMessage: message,
      source: `Task ${this.detail().info.id}`,
      canOpenCliConfig: this.canOpenCliConfigForCurrentJob(message),
    });
    return message;
  }

  private applyExecutionState(
    execution: import('../../models/task.model').CliExecution | null,
  ): void {
    if (!execution) return;
    this.cliPoll.applyExecution(execution);
    // 'stopped' is the deliberate-kill status (user pause, Pause-&-Send,
    // watchdog kill, host shutdown). It is not a crash and must NOT open
    // the failure modal; otherwise every Pause-&-Send produces a false
    // alarm. Clear any stale error banner left over from a real prior
    // failure on the same job so the UI does not look broken.
    if (execution.status === 'stopped') {
      this.errorMsg.set(null);
      return;
    }
    if (shouldShowFailureToast(execution)) {
      const message =
        execution.exitCode === null
          ? 'Task execution failed.'
          : `Task execution failed with exit code ${execution.exitCode}.`;
      this.errorMsg.set(message);

      // The backend keeps the failed CliExecution in memory until the next run,
      // so the same snapshot arrives on every detail refresh and on every job
      // re-open. Without de-duping we'd block the detail view behind a modal
      // every 2 s. Key by taskKey + startedAt so a fresh failure (different
      // startedAt) still surfaces.
      const failureKey = `${execution.taskKey}|${execution.startedAt}`;
      if (this.lastShownFailureKey === failureKey) return;
      this.lastShownFailureKey = failureKey;

      this.errorDialog.show(message, {
        title: 'Task execution failed',
        fallbackMessage: message,
        source: `Task ${this.detail().info.id}`,
        output: { execution, cliOutput: this.cliOutput() },
      });
    }
  }

  isProgress(): boolean {
    return this.detail().info.state === TaskState.Progress;
  }

  /** Route lane decisions to the parent and local controls to this detail view. */
  onTriageAction(payload: TriageActionPayload): void {
    if (this.mutationsBlocked() || this.triageActingId() !== null) return;
    const { id, intent } = payload;
    if ((id === 'reissue-escalated' || id === 'accept-escalated') && !payload.reissueInstructions && !payload.operatorOverride) {
      this.escalationSummaryRef?.openDecision(id);
      return;
    }
    switch (intent.kind) {
      case 'move':
        this.triageActingId.set(id);
        this.triageMoveRequested.emit({ targetState: intent.targetState, actionId: id, reissueInstructions: payload.reissueInstructions, operatorOverride: payload.operatorOverride, reason: payload.reason });
        return;
      case 'moveToTop':
        this.triageActingId.set(id);
        this.triageMoveToTopRequested.emit({ actionId: id });
        return;
      case 'delete':
        this.triageActingId.set(id);
        this.triageDeleteRequested.emit({ actionId: id });
        return;
      case 'start':
        this.triageActingId.set(id);
        this.triageStartRequested.emit({ actionId: id });
        return;
      case 'stop':
        this.triageActingId.set(id);
        this.stopJob();
        // Clear the action latch after requesting a local or remote stop.
        queueMicrotask(() => this.triageActingId.set(null));
        return;
      case 'editPrompt':
        this.layout.openPromptTab('description');
        this.startEdit('prompt');
        return;
      case 'showActivity':
        this.selectPane('runs');
        return;
      case 'exclusive': this.triageExclusiveRequested.emit(intent.on); return;
    }
  }

  /** Resets the per-button spinner after a triage action settles. */
  clearTriageActing(): void {
    this.triageActingId.set(null);
  }

  /** Keeps j/k global but gives arrow paging only to task navigation focus.
   * Enter runs the primary action only from the card surface itself, so a
   * focused button, link, tab, summary or menu item keeps its own Enter.
   * Escape remains owned by ModalStackService. */
  @HostListener('document:keydown', ['$event'])
  onTriageKey(event: KeyboardEvent): void {
    if (!taskDetailShortcutTargetAllowed(event)) return;
    const boardOwnsFocus = taskNavigationOwnsFocus(event);
    if (this.editingPrompt()) return;
    if (this.showLogOverlay() || this.showCliConfig()) return;

    switch (event.key) {
      case 'j':
      case 'ArrowDown':
      case 'ArrowRight':
        if (!boardOwnsFocus && event.key.startsWith('Arrow')) return;
        event.preventDefault();
        this.nextInLaneRequested.emit();
        return;
      case 'k':
      case 'ArrowUp':
      case 'ArrowLeft':
        if (!boardOwnsFocus && event.key.startsWith('Arrow')) return;
        event.preventDefault();
        this.prevInLaneRequested.emit();
        return;
      case 'Enter':
        if (!taskDetailPrimaryShortcutAllowed(event) || this.mutationsBlocked() || this.triageActingId() !== null) return;
        this.triagePrimaryShortcut.emit();
        event.preventDefault();
        return;
    }
  }

  startEdit(which: 'prompt') {
    if (this.isRunning()) return;
    if (which === 'prompt') {
      this.promptDraftValue = this.detail().promptMarkdown ?? '';
      this.editingPrompt.set(true);
    }
  }

  openReviewAttempt(attemptId: string): void {
    this.selectPane('runs');
    this.reviewAttemptFocus.set(attemptId);
  }

  cancelEdit(which: 'prompt') {
    if (which === 'prompt') this.editingPrompt.set(false);
  }

  saveFile(fileName: string) {
    if (this.isRunning()) return;
    if (fileName !== 'prompt.md') return;
    this.saveFileContent(fileName, this.promptDraftValue);
  }

  saveFileContent(fileName: string, content: string) {
    if (this.isRunning()) return;
    this.jobService
      .updateJobFile(this.detail().info.id, fileName, content, this.detail().info.watchPath)
      .subscribe({
        next: () => {
          if (fileName === 'prompt.md') this.editingPrompt.set(false);
          this.artifactsService.refresh();
          this.fileSaved.emit();
        },
        error: (err) => this.showError(err),
      });
  }

  handleFileKeydown(event: KeyboardEvent, fileName: string): void {
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 's') {
      event.preventDefault();
      this.saveFile(fileName);
    }
  }

  // GitPaneService facades retained for existing same-class call sites.

  refreshGit(): void {
    this.git.refresh();
  }
  openInVsCode(): void {
    this.git.openInVsCode();
  }
  generateCommitMessage(): void {
    if (this.isRunning() || !this.commitActionsAvailable()) return;
    this.git.generateCommitMessage();
  }
  addCommitFromMenu(): void {
    if (this.isRunning() || !this.commitActionsAvailable() || this.committing()) return;
    const initial = this.git.commitMessage();
    const message = window.prompt('Commit message', initial);
    if (message === null) return;
    const trimmed = message.trim();
    if (!trimmed) return;
    this.git.commitMessage.set(trimmed);
    this.git.commit();
  }

  // ClaudeSessionPollService formatting facades.

  formatTokens(n: number): string {
    return formatTokens(n);
  }

  claudeSessionTooltip(): string {
    return claudeSessionTooltip(this.claudeSession());
  }

  formatRateWindow(window: string | null): string {
    return formatRateWindow(window);
  }

  formatResetIn(epochSeconds: number): string {
    return formatResetIn(epochSeconds, this.nowTick());
  }

  rateLimitTooltip(): string {
    return rateLimitTooltip(this.claudeRateLimit());
  }

  stateLabel(state: string): string {
    return stateLabel(state);
  }

  formatTime(dateStr: string): string {
    return formatTime(dateStr);
  }

  formatDate(dateStr: string): string {
    return formatDate(dateStr);
  }

  formatDateTime(dateStr: string): string {
    return formatDateTime(dateStr);
  }

  isCliError(): boolean {
    const msg = this.errorMsg();
    return isCliErrorMessage(msg);
  }

  openCliConfig(): void {
    // Copilot removed: no CLI exposes the inline path/token config card.
    return;
    this.showCliConfig.set(true);
    this.cliTestResult.set(null);
    this.jobService.getCliSettings().subscribe({
      next: (settings) => {
        this.cliStatus.set(settings);
        this.cliPathDraft.set(settings.path);
      },
      error: (err) => this.showError(err),
    });
  }

  dismissError(): void {
    this.errorMsg.set(null);
    this.showCliConfig.set(false);
  }

  testCliPath(): void {
    const path = this.cliPathDraft().trim();
    if (!path) return;
    this.cliTesting.set(true);
    this.cliTestResult.set(null);
    this.jobService.testCliPath(path).subscribe({
      next: (result) => {
        this.cliTestResult.set(result);
        this.cliTesting.set(false);
      },
      error: (err) => {
        this.cliTesting.set(false);
        this.showError(err);
      },
    });
  }

  saveCliPath(): void {
    const path = this.cliPathDraft().trim();
    if (!path) return;
    this.cliTesting.set(true);
    this.jobService.setCliPath(path).subscribe({
      next: (result) => {
        this.cliStatus.set(result);
        this.cliTestResult.set(null);
        this.cliTesting.set(false);
        if (result.available) {
          this.errorMsg.set(null);
          this.showCliConfig.set(false);
        }
      },
      error: (err) => {
        this.cliTesting.set(false);
        this.showError(err);
      },
    });
  }

  saveToken(): void {
    const token = this.tokenDraft().trim();
    if (!token) return;
    this.tokenSaving.set(true);
    this.jobService.setGitHubToken(token).subscribe({
      next: (result) => {
        this.cliStatus.set(result);
        this.tokenSaving.set(false);
        this.tokenDraft.set('');
        if (result.hasToken && result.available) {
          this.errorMsg.set(null);
        }
      },
      error: (err) => {
        this.tokenSaving.set(false);
        this.showError(err);
      },
    });
  }

  onProjectChange(targetWatchPath: string) {
    if (targetWatchPath === this.detail().info.watchPath) return;
    this.jobService
      .changeProject(this.detail().info.id, targetWatchPath, this.detail().info.watchPath)
      .subscribe({
        next: () => this.projectChanged.emit(targetWatchPath),
        error: (err) => this.showError(err),
      });
  }

  private canOpenCliConfigForCurrentJob(message: string | null | undefined): boolean {
    // Copilot removed: no CLI exposes the inline config card.
    void message;
    return false;
  }
}
