import { cardShortVersion } from '../../../../models/card-short-version';
import { BoardDocumentCardDirective } from '../../document-focus/board-document-card';
import { CardWaitingLineComponent } from '../../../../components/card-waiting-line/card-waiting-line';
import { deriveActiveTaskRun } from '../../../../services/run-activity.util';
import { identityDisplay } from '../../../../components/identity-chip/identity-display';
import { HostAliasService } from '../../../../components/identity-chip/host-alias.service';
import { IdentityChipComponent } from '../../../../components/identity-chip/identity-chip.component';
import { commitEmptyTone, decisionTone, dependencyTone, executionTone, gradeTone, issueTone, loopTone, mergeTone, phaseTone, reviewTone } from './task-card-status-tones';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ChangeDetectionStrategy, Component, ElementRef, OnDestroy, OnInit, computed, effect, inject, input, output, signal, viewChild } from '@angular/core';
import { TaskState, isTerminalTaskState, type AutoLoopSnapshot, type TaskExecutionLocation, type TaskInfo, type PendingIntent } from '../../../../models/task.model';
import { readyWaitReason } from '../../../../models/ready-wait-reason';
import { RemoteDispatchRejectionComponent } from '../../../../components/remote-dispatch-rejection/remote-dispatch-rejection.component';
import { GitSummaryService } from '../../../../services/git-summary.service';
import { TaskService } from '../../../../services/task.service';
import { TaskSectionAccessService } from '../../../../services/task-section-access.service';
import { allowsDragReorder } from '../../../../services/lane-sort.util';
import { isReadyQueueHead } from '../ready-lane-split.util';
import { BoardMutationsService } from '../../state/board-mutations.service';
import { readyQueueReorder } from '../../state/ready-queue-order';
import { LaneCollapseService } from '../../state/lane-collapse.service';
import { focusVisibleLaneStates } from '../board-lane-layout.util';
import { ClientService } from '../../../../services/client.service';
import { CodeReviewActivityStore } from '../../../../services/code-review-activity.store';
import { projectIdentity } from '../../../../services/project-identity.util';
import { TagRegistryStore } from '../../../../services/tag-registry.store';
import { TagProposalsComponent } from '../../../../components/tag-proposals/tag-proposals.component';
import {
  buildCardCtxMenuItems,
  cardMoveTarget,
  MOVE_BOTTOM_ID,
  MOVE_TOP_ID,
  type ReadyQueueEdge,
  buildCodeReviewGradeBadge,
  buildVisibleDependencyChip,
  buildCommitChainTooltip,
  buildCommitChainView,
  buildCommitEmptyBadge,
  buildCompactReason,
  buildCooldownRetryBanner,
  currentIntegrationStatus,
  buildEffectiveModelChip,
  buildExecutionBadge,
  buildGitStateBadge,
  buildExternalDoneBadge,
  buildLoopTooltip,
  buildMergeSignal,
  buildModeBadge,
  buildOutcomeIssueBadge,
  buildPendingTooltip,
  buildPhaseBadge,
  buildPipelineDots,
  buildReviewBadge,
  buildTagChips,
  buildTaskTypeChip,
  buildTokenBubble,
  resolveDependencyTarget,
  cardNeedsAttention,
  commitChainVariant,
  formatTokens,
  taskTypeIconName,
  FILTER_DEPENDENTS_ID,
  DELETE_ID,
  type CommitChainView,
  type CommitEmptyBadge,
  type DependencyChip,
  buildBriefCheckBadge,
} from './task-card-view-model';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { TaskStatusPopoverDirective } from '../../../../components/task-status-card';
import { MenuComponent, MenuItemClickEvent } from '@studio/ui/components/menu/index';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { ModelLevelIndicatorComponent } from '../../../../components/model-level-indicator/model-level-indicator.component';
import { ModelMigrationBadgeComponent } from '../../../../components/model-migration-badge/model-migration-badge.component';
import { RunDispositionBadgesComponent } from '../run-disposition-badges/run-disposition-badges.component';
import { IntegrationStatusBadgeComponent } from '../../../../components/integration-status-badge/integration-status-badge.component';
import { ReviewDecisionBadgesComponent } from '../review-decision-badges/review-decision-badges.component';
import { TaskLiveStatusComponent, taskLiveStatusHost } from '../../../../components/task-live-status/task-live-status.component';
import { TaskPreviewComponent } from '../../../../components/task-preview/task-preview.component';
import { HoverInspectorDirective, cardUsageTarget } from '../../../hover-inspector';
import { TaskCardQuotaWaitComponent } from '../task-card-quota-wait/task-card-quota-wait.component';
import { taskCardNow } from './task-card-clock';
import { NotificationService } from '@studio/ui/services/notification.service';
import { copyTextToClipboard } from '../../../../services/clipboard.util';
import { deriveStalledTaskState, isTaskRunActive } from '../../../../services/run-activity.util';
import { BoardFiltersService } from '../../state/board-filters.service';
import { TaskSelectionService } from '../../../task-detail/runtime';
import { PostProcessingActivityComponent } from '../post-processing-activity/post-processing-activity.component';
import { TestEvidenceStatusComponent } from '../../../test-evidence';
import { CopyableTaskKeyComponent } from '../../../../components/copyable-task-key/copyable-task-key.component';
import { ReviewerSession } from '../../../../services/reviewer-session.service';
import { CodexSignInDialogService, ClaudeSignInDialogService, ProviderAuthStatusService, modelCliVersionWaitReason, providerAuthWaitReason } from '../../../remote-hosts';
import { buildDecisionBadge, decisionBlockReason, decisionBlockers } from '../../../../models/decision-card-presentation';
import { TaskCardDecisionChipsComponent } from '../task-card-decision-chips/task-card-decision-chips.component';
import { FailureInterventionChipComponent } from '../failure-intervention-chip/failure-intervention-chip.component';
import { BetterCandidateLinesComponent } from '../../../../components/better-candidate-lines/better-candidate-lines.component';
import { BatchMemberComponent } from '../../../batch-gate/batch-member/batch-member';
import { ReviewQueuePillComponent } from '../review-queue-pill/review-queue-pill';
import { CardEnvironmentBadgesComponent } from '../../../deployments/components/card-environment-badges/card-environment-badges';
import { handleReviewPriorityAction } from './review-priority-action';
import { TaskCardQuotaNoticeComponent } from '../../../quota';
import { DossierSliceLinkComponent } from '../../../../components/dossier-slice-link/dossier-slice-link';
import { AcceptanceReadinessNoteComponent } from '../../../acceptance-readiness/lazy';
import { ServerCheckoutNoticeComponent } from '../../../server-checkout';
import { holdsReturnedFocus } from '@studio/ui/directives/modal-focus.directive';
import { ReleaseWaitLinkComponent } from '../release-wait-link/release-wait-link';
import { TaskCardLaneFactsComponent } from '../task-card-lane-facts/task-card-lane-facts';
import { IconComponent } from '../../../../components/icon/icon.component';
// Shared clock keeps relative timestamps in lockstep without NG0100 changes.
const nowTick = signal(Date.now());
if (typeof window !== 'undefined') {
  setInterval(() => nowTick.set(Date.now()), 30_000);
}
@Component({
  selector: 'app-task-card, app-job-card',
  standalone: true,
  imports: [IconComponent, BoardDocumentCardDirective, CardWaitingLineComponent, IdentityChipComponent, StatusIndicatorComponent, TaskCardDecisionChipsComponent, TooltipDirective, TaskStatusPopoverDirective, MenuComponent, StudioIconComponent, HoverInspectorDirective, ModelLevelIndicatorComponent, ModelMigrationBadgeComponent, RunDispositionBadgesComponent, IntegrationStatusBadgeComponent, ReviewDecisionBadgesComponent, PostProcessingActivityComponent, TestEvidenceStatusComponent, TaskLiveStatusComponent, TaskPreviewComponent, TaskCardQuotaWaitComponent, CopyableTaskKeyComponent, FailureInterventionChipComponent, BetterCandidateLinesComponent, RemoteDispatchRejectionComponent, TagProposalsComponent, BatchMemberComponent, ReviewQueuePillComponent, TaskCardQuotaNoticeComponent, CardEnvironmentBadgesComponent, DossierSliceLinkComponent, AcceptanceReadinessNoteComponent, ServerCheckoutNoticeComponent, ReleaseWaitLinkComponent, TaskCardLaneFactsComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './task-card.component.html',
  styleUrl: './task-card.component.scss',
})
export class TaskCardComponent implements OnInit, OnDestroy {
  readonly job = input.required<TaskInfo>();
  readonly shortVersion = computed(() => cardShortVersion(this.job()));
  /** State-to-tone maps for the card's status indicators (AGT-3403). */
  protected readonly gradeTone = gradeTone;
  protected readonly decisionTone = decisionTone;
  protected readonly dependencyTone = dependencyTone;
  protected readonly phaseTone = phaseTone;
  protected readonly executionTone = executionTone;
  protected readonly loopTone = loopTone;
  protected readonly reviewTone = reviewTone;
  protected readonly issueTone = issueTone;
  protected readonly mergeTone = mergeTone;
  protected readonly commitEmptyTone = commitEmptyTone;
  readonly compact = input<boolean>(false);
  readonly mutationsBlocked = input<boolean>(false);
  /**
   * F2: when set and matches this card's job id, the card renders the
   * "just created" pulse highlight and scrolls itself into view on the
   * board. The host clears the signal after one animation cycle.
   */
  readonly highlightJobId = input<string | null>(null);
  readonly deleteRequested = output<TaskInfo>();
  /**
   * F5: emitted when the user clicks the inline "Pick next" affordance
   * on a 2-ready card. The host wires this to `moveJobToTop` so the
   * runner picks it up on the next cycle.
   */
  readonly pickNextRequested = output<TaskInfo>();
  private readonly hostRef = inject(ElementRef<HTMLElement>);
  private readonly openTask = viewChild<ElementRef<HTMLButtonElement>>('openTask');
  /** True when this card should render the just-created highlight. */
  readonly isJustCreated = computed(() => this.highlightJobId() === this.job().id);
  /** Scroll a newly created card into view; take the focus the closed create dialog dropped or handed back to its opener (AGT-3834). */
  private readonly scrollEffect = effect(() => {
    if (!this.isJustCreated()) return;
    queueMicrotask(() => {
      try {
        const active = document.activeElement;
        if (!active || active === document.body || holdsReturnedFocus(active)) {
          this.openTask()?.nativeElement.focus({ preventScroll: true });
        }
        this.hostRef.nativeElement.scrollIntoView({ behavior: 'smooth', block: 'nearest', inline: 'nearest' });
      } catch { /* SSR / detached DOM — ignore */ }
    });
  });
  private readonly gitSummary = inject(GitSummaryService);
  private readonly clients = inject(ClientService);
  private readonly humanOwnerNames = effect(() => {
    if (this.job()?.ownerClientId?.startsWith('usr_')) this.clients.loadHumanNames();
  });
  private readonly tagRegistry = inject(TagRegistryStore);
  private readonly projectTagsEffect = effect(() => { if (this.job().tags?.length) this.tagRegistry.ensureProject(this.job().projectName); });
  private readonly codeReviewActivity = inject(CodeReviewActivityStore);
  private readonly providerAuthStatus = inject(ProviderAuthStatusService); readonly codexSignIn = inject(CodexSignInDialogService); readonly claudeSignIn = inject(ClaudeSignInDialogService);
  private stopPolling: (() => void) | null = null;
  readonly taskTypeChip = computed(() => buildTaskTypeChip(this.job().taskType));
  readonly taskTypeIconName = taskTypeIconName;
  readonly issueLabel = computed(() => this.job().key || this.job().id);
  /**
   * Mode badge (planning / research). Null for coding so the board stays quiet
   * for the default mode; planning and research cards become recognizable at a
   * glance. See {@link buildModeBadge}.
   */
  readonly modeBadge = computed(() => buildModeBadge(this.job().mode));
  /** AGT-2795: decision kind badge (title) and the Pick next block explanation. */
  readonly decisionBadge = computed(() => buildDecisionBadge(this.job(), (id) => this.clients.byId().get(id)?.displayName));
  readonly decisionBlockTooltip = computed(() => decisionBlockReason(decisionBlockers(this.job())));
  readonly tagChips = computed(() => buildTagChips(this.job().tags, this.tagRegistry.byIdForProject(this.job().projectName), this.job().state));
  readonly publishableChip = computed(() => {
    if (this.job().mode === 'concept' || this.job().state !== TaskState.Completed) return null;
    const labels = this.job().publishSignal?.labels ?? [];
    if (labels.length === 0) return null;
    return { labels, text: labels.join(', ') };
  });
  /** AGT-3587: the one Ready card per project the runner takes next. */
  readonly isPickupNext = computed(() => isReadyQueueHead(this.job(), this.jobs.runnerStatus()));
  /** Queue edge moves are available only when the Ready lane uses manual order. */
  readonly canReorderReady = computed(() => {
    const strategy = this.jobs.laneSortStrategies()[this.job().projectName]?.['2-ready'];
    return !strategy || allowsDragReorder(strategy);
  });
  /** True for queued Ready cards that "Move to top" can promote; the head card is already next. */
  readonly canPickNext = computed(() => this.job().state === TaskState.Ready && !this.isPickupNext() && !this.mutationsBlocked());

  onPickNextClick(event: Event) {
    event.stopPropagation();
    if (this.mutationsBlocked() || !this.canReorderReady()) return;
    const blocked = this.decisionBlockTooltip();
    if (blocked) {
      this.notifications.info(blocked);
      return;
    }
    this.pickNextRequested.emit(this.job());
  }
  readonly ownerChip = computed(() => {
    const ownerId = this.job().ownerClientId;
    if (!ownerId) return null;
    const owner = this.clients.resolve(ownerId);
    const kind = owner.kind === 'human' ? 'human' : null;
    return { id: owner.id, name: owner.displayName, kind, label: identityDisplay(owner.id, { name: owner.displayName, kind }).label };
  });

  // Live working-tree state (branch + uncommitted file count) only makes
  // sense while the agent is actively touching the repo. In review lanes
  // the task is "frozen" against a specific commit and live state would
  // misrepresent it (the board's project status is shared across cards;
  // a card sitting in 5-human-review must not advertise the dev branch
  // someone else just switched to). Pre-work and post-review lanes carry
  // no useful per-task git context either, so the pill is suppressed
  // everywhere except 3-progress.
  private static readonly LANES_WITH_GIT = new Set<string>([
    TaskState.Progress,
  ]);

  readonly gitPill = computed(() => {
    if (!TaskCardComponent.LANES_WITH_GIT.has(this.job().state)) return null;
    const projectName = this.job().projectName;
    const summary = this.gitSummary.value().find(s => s.projectName === projectName);
    return summary && summary.isRepo ? summary : null;
  });

  /**
   * Commit-chain view model (AC#1/#4). Reads the attributed `commits[]`
   * chain (single source of truth), falling back to the legacy singular
   * `commit` only when `commits[]` is absent. Never sources commit data
   * from repo HEAD / the working tree - that was bug (1) ("main: 20 files"
   * leaking into review lanes).
   */
  readonly commitChainView = computed<CommitChainView | null>(() => {
    const variant = commitChainVariant(this.job().state);
    if (!variant) return null;
    return buildCommitChainView(this.job(), variant);
  });

  /**
   * Zero-commit diagnostic for review-lane cards (AC#3, bug (3)). See
   * {@link buildCommitEmptyBadge}.
   */
  readonly commitEmptyBadge = computed<CommitEmptyBadge | null>(() => buildCommitEmptyBadge(this.job()));

  readonly gitTooltip = computed(() => {
    const g = this.gitPill();
    if (!g) return '';
    return `Branch: ${g.branch ?? '(detached)'}\n${g.filesChanged} changed file(s) in ${g.rootPath}\n+${g.totalAdded} / −${g.totalRemoved}`;
  });

  /**
   * Commit-chain tooltip. A single commit lists the files it touched; a
   * multi-commit chain lists every SHA with its subject and rolled-up file
   * total so a card carrying auto-review concerns makes the affected scope
   * visible without opening the job. HTML escaping is handled by the tooltip
   * controller's DOMPurify pass.
   */
  readonly commitTooltip = computed(() => buildCommitChainTooltip(this.job()));

  ngOnInit(): void { this.stopPolling = this.gitSummary.ensurePolling(); }
  ngOnDestroy(): void { this.stopPolling?.(); }

  /** AGT-4727: "Brief check" while the check holds the card, or its open findings. */
  readonly briefCheckBadge = computed(() => buildBriefCheckBadge(this.job()));

  phaseBadge() {
    if (this.job().state === TaskState.AutoReview) return null;
    return buildPhaseBadge(this.job().phase, this.job().steerPendingSince ?? this.job().phaseEnteredAt, taskCardNow(), this.job().state);
  }

  private readonly hostAliases = inject(HostAliasService);
  protected readonly showManualPickupStatus = computed(() => {
    const task = this.job();
    if (task.state !== TaskState.Ready || !task.executionLocation?.configuredRunnerId
        || task.executionLocation.lastRejection?.code === 'host-disk-pressure') return false;
    const wait = readyWaitReason(task);
    return wait.kind === 'runner' && wait.code === 'manual-mode';
  });

  /** Deduplicate only when the live-status presentation actually includes a host. */
  readonly statusNamesHost = computed(() => deriveActiveTaskRun(this.job())?.kind === 'remote'
    && !!taskLiveStatusHost(this.job(), this.hostAliases));

  executionBadge() { return buildExecutionBadge(this.job()); }

  readonly displayedExecutionLocation = computed<TaskExecutionLocation | null>(() => {
    const job = this.job();
    if (job.executionLocation) return job.executionLocation;
    const runner = job.state === TaskState.Progress ? job.runner : null;
    if (!runner?.isRemote) return null;
    return {
      state: 'remote-running',
      executionKind: 'remote',
      runnerId: runner.runnerName || runner.runnerId,
      hostDisplayName: runner.hostname,
      startedAt: runner.acquiredAt,
      lastHeartbeat: runner.acquiredAt,
      lastActivityAt: runner.acquiredAt,
      connectionState: 'connected',
      leaseState: 'active',
      trustReason: 'The task server holds the fenced run lease.',
    };
  });

  readonly reviewBadge = computed(() => buildReviewBadge(this.job().summaryState));

  /**
   * "extern erledigt" badge for a task completed out-of-band and reconciled via
   * the external-completion endpoint. Null on every task finished through the
   * normal runner/review path. See {@link buildExternalDoneBadge}.
   */
  readonly externalDoneBadge = computed(() => buildExternalDoneBadge(this.job()));

  /**
   * Quality-grade badge (ASS-1657). The automatic code-review step grades every
   * pipelined task A/B/C/D and hangs a `code-review:grade-{a-d}` tag; this lifts
   * that grade into a prominent colour-coded badge. Null until the grade step
   * has run. See {@link buildCodeReviewGradeBadge}.
   */
  readonly codeReviewGradeBadge = computed(() => buildCodeReviewGradeBadge(this.job().tags));

  /**
   * Git-integration-state badge (ASS-1665). Pure lane-derived: pre-merge (work
   * on the task branch) / post-merge (in develop) / tagged (archived). No
   * `state` key rename and no new backend field — see {@link buildGitStateBadge}.
   */
  readonly gitStateBadge = computed(() => buildGitStateBadge(this.job()));

  readonly pipelineDots = computed(() => buildPipelineDots(this.job()));

  readonly changeContext = computed(() => {
    if (this.job().mode === 'concept') return null;
    const live = this.gitPill();
    const gitState = this.gitStateBadge();
    const commits = this.commitChainView();
    const empty = this.commitEmptyBadge();
    if (!live && !gitState && !commits && !empty) return null;

    const liveBranch = live?.branch ?? null;
    const liveMatchesGitState = !!live && (!gitState || gitState.label === 'main checkout' || liveBranch === gitState.label);
    const displayLive = liveMatchesGitState ? live : null;
    const displayGitState = displayLive ? null : gitState;
    const sharedCheckout = displayGitState?.label === 'main checkout';
    const kind = displayLive || sharedCheckout ? 'worktree' : displayGitState?.kind === 'tagged' ? 'archive' : 'branch';
    // `label` stays the compact semantic code ('WT' / 'BR' / 'TAG') consumed by
    // the change-context specs, but it is NO LONGER rendered on the card: the
    // operator could not decode "BR" (AGT-2046). The card now shows a branch /
    // archive icon plus the branch name and a plain-text tooltip instead.
    const label = displayLive || sharedCheckout ? 'WT' : displayGitState?.kind === 'tagged' ? 'TAG' : 'BR';
    const value = displayLive?.branch || displayGitState?.label || '';
    const refTooltip = kind === 'archive'
      ? `Archived${value ? `: ${value}` : ''} — out of the active git flow.`
      : kind === 'worktree'
        ? `Working tree${value ? `: ${value}` : ''}`
        : `Branch${value ? `: ${value}` : ''}`;
    const summary = displayLive
      ? displayLive.filesChanged === 0 ? 'clean' : `${displayLive.filesChanged} ${displayLive.filesChanged === 1 ? 'file' : 'files'}`
      : commits ? `${commits.totalCount} ${commits.totalCount === 1 ? 'commit' : 'commits'}`
        : empty?.label ?? (displayGitState?.kind === 'pre-merge' ? 'no commits yet' : null);
    const stat = displayLive && (displayLive.totalAdded || displayLive.totalRemoved)
      ? `+${displayLive.totalAdded}/-${displayLive.totalRemoved}`
      : null;
    const tooltip = [
      displayLive ? this.gitTooltip() : null,
      displayGitState?.tooltip ?? null,
      empty?.tooltip ?? null,
    ].filter((part): part is string => !!part).join('\n\n');

    return { kind, label, refTooltip, value, summary, stat, tooltip };
  });

  readonly mergeSignal = computed(() => buildMergeSignal(this.job()));
  readonly integrationStatus = computed(() => this.job().mode === 'concept' ? null : currentIntegrationStatus(this.job()));
  readonly needsAttention = computed(() => cardNeedsAttention(this.job()));
  readonly outcomeIssueBadge = computed(() => buildOutcomeIssueBadge(this.job()));
  readonly currentPendingIntent = computed(() =>
    isTerminalTaskState(this.job().state) ? null : this.job().pendingIntent ?? null);
  readonly currentAutoLoop = computed(() =>
    this.job().state === TaskState.Progress ? this.job().autoLoop ?? null : null);
  readonly currentQuotaWait = computed(() =>
    this.job().state === TaskState.Progress ? this.job().quotaWait ?? null : null);
  /** Show a user-triggered review running after leaving the detail pane. */
  readonly codeReviewRunning = computed(() => {
    const job = this.job();
    return this.codeReviewActivity.isRunning(
      CodeReviewActivityStore.key(job.watchPath, job.id),
    );
  });

  /** Hot-state threshold: amber pill once the loop is at 80% of the iteration cap. */
  readonly loopHot = computed(() => {
    const al = this.currentAutoLoop();
    if (!al || al.maxIterations <= 0) return false;
    return al.iteration / al.maxIterations >= 0.8;
  });

  loopTooltip(al: AutoLoopSnapshot): string { return buildLoopTooltip(al); }

  pendingTooltip(pi: PendingIntent): string { return buildPendingTooltip(pi); }

  /** Compact tokens label: 850 -> "850", 2400 -> "2.4k", 850000 -> "850k", 3_100_000 -> "3.1M". */
  formatTokens(n: number): string { return formatTokens(n); }

  /**
   * Token-bubble descriptor: returns null when the task has no recorded
   * orchestrator activity (input + output + cacheRead + cacheWrite == 0).
   */
  readonly tokenBubble = computed(() => buildTokenBubble(this.job().tokenSummary));
  readonly usageInspector = computed(() => this.tokenBubble() ? cardUsageTarget(this.job()) : null); // AGT-5028 hover inspector

  readonly effectiveModelChip = computed(() => buildEffectiveModelChip(this.job(), this.clients.resolve(this.job().ownerClientId)));

  readonly identity = computed(() => projectIdentity(this.job().projectName));

  readonly isRunning = computed(() =>
    this.job().state === TaskState.Progress && isTaskRunActive(this.job()));
  readonly stalledState = computed(() => deriveStalledTaskState(this.job(), nowTick()));
  /** Show the retry countdown for a progress card in failed backoff. */
  readonly cooldownBanner = computed(() => buildCooldownRetryBanner(this.job(), taskCardNow()));

  /** Show the backend-computed dependency state when this card waits. */
  readonly dependencyChip = computed(() => buildVisibleDependencyChip(this.job()));
  readonly providerAuthWait = computed(() => this.providerAuthStatus.loaded()
    ? modelCliVersionWaitReason(this.job(), this.providerAuthStatus.capabilitySnapshots())
      ?? providerAuthWaitReason(this.job(), this.providerAuthStatus.statuses(), this.providerAuthStatus.links())
    : null);

  protected readonly compactReason = computed(() =>
    buildCompactReason(this.job(), this.stalledState(), this.isRunning()));

  readonly relativeActivity = computed(() => {
    const dateStr = this.job().lastActivity;
    if (!dateStr) return 'never';
    const diff = taskCardNow() - new Date(dateStr).getTime();
    const mins = Math.floor(diff / 60000);
    if (mins < 1) return 'just now';
    if (mins < 60) return mins + 'm ago';
    const hrs = Math.floor(mins / 60);
    if (hrs < 24) return hrs + 'h ago';
    return Math.floor(hrs / 24) + 'd ago';
  });

  // Context menu actions.
  private readonly notifications = inject(NotificationService);
  private readonly jobs = inject(TaskService);
  private readonly taskAccess = inject(TaskSectionAccessService);
  private readonly boardMutations = inject(BoardMutationsService);
  private readonly laneFocus = inject(LaneCollapseService).focusedContainer;
  private readonly selection = inject(TaskSelectionService);
  private readonly boardFilters = inject(BoardFiltersService);
  readonly cardContextMenu = signal<{ x: number; y: number } | null>(null);
  /** Disables Move to top / bottom when the card already sits at that edge. */
  private readonly readyQueueEdge = computed<ReadyQueueEdge | null>(() => {
    const job = this.job();
    if (job.state !== TaskState.Ready) return null;
    const lane = this.jobs.laneJobs(TaskState.Ready);
    if (!lane.some((j) => j.id === job.id && j.watchPath === job.watchPath)) return null;
    return {
      first: readyQueueReorder(lane, job, 'top') === null,
      last: readyQueueReorder(lane, job, 'bottom') === null,
    };
  });

  private readonly reviewer = inject(ReviewerSession);
  readonly cardCtxMenuItems = computed(() => buildCardCtxMenuItems(
    this.job(), this.mutationsBlocked(),
    focusVisibleLaneStates(this.laneFocus()), this.readyQueueEdge(),
    {
      canReorder: this.canReorderReady(),
      reviewsOnly: this.reviewer.reviewsOnly(this.job().projectName),
      productSession: this.taskAccess.productSession(),
      readOnlySession: this.taskAccess.readOnlySession(),
    }));

  /** AGT-2029: open the dependency this card is waiting on (see resolveDependencyTarget). */
  navigateToDependency(chip: DependencyChip, event: MouseEvent): void {
    event.preventDefault();
    event.stopPropagation();
    const target = resolveDependencyTarget(chip, this.jobs.jobs());
    if (target) {
      this.selection.openDetail(target);
      return;
    }
    this.notifications.info(
      chip.targetKey
        ? `${chip.targetKey} is not loaded in the current workspace view.`
        : 'That dependency could not be opened.',
    );
  }

  openCardContextMenu(event: MouseEvent): void {
    event.preventDefault();
    event.stopPropagation();
    this.openCardMenuAt(event.clientX, event.clientY);
  }

  /**
   * A11y: keep the card actions (incl. Delete) reachable without a mouse now
   * that the hover trash button is gone. The Menu/Application key and Shift+F10
   * are the platform convention for "open the context menu on the focused
   * element"; we anchor the menu to the focused card's top-left corner.
   */
  onCardKeyDown(event: KeyboardEvent): void {
    const isContextMenuKey = event.key === 'ContextMenu'
      || (event.shiftKey && event.key === 'F10');
    if (!isContextMenuKey) return;
    event.preventDefault();
    event.stopPropagation();
    const rect = this.hostRef.nativeElement.getBoundingClientRect();
    this.openCardMenuAt(rect.left + 12, rect.top + 12);
  }

  private openCardMenuAt(x: number, y: number): void {
    this.cardContextMenu.set({ x, y });
  }

  closeCardContextMenu(): void {
    this.cardContextMenu.set(null);
  }

  onCardCtxMenuItemClick(ev: MenuItemClickEvent): void {
    const job = this.job();

    if (handleReviewPriorityAction(ev.id, job, this.mutationsBlocked(), this.jobs, this.notifications)) return;
    if (ev.id === MOVE_TOP_ID || ev.id === MOVE_BOTTOM_ID) {
      if (this.mutationsBlocked() || !this.cardCtxMenuItems().some(
        (item) => item.kind === 'row' && item.id === ev.id && !item.disabled,
      )) return;
      this.boardMutations.moveToQueueEdge(job, ev.id === MOVE_TOP_ID ? 'top' : 'bottom');
      return;
    }
    const moveTarget = cardMoveTarget(ev.id);
    if (moveTarget) {
      if (this.mutationsBlocked() || !this.cardCtxMenuItems().some(
        (item) => item.kind === 'row' && item.id === ev.id && !item.disabled,
      )) return;
      this.boardMutations.changeStateFromDetail(job, moveTarget, false);
      return;
    }

    if (ev.id === DELETE_ID) {
      if (this.mutationsBlocked()) return;
      // Same flow as the old hover trash button: emit and let the parent own
      // the confirm/undo prompt. Delete semantics are unchanged.
      this.deleteRequested.emit(job);
      return;
    }
    if (ev.id === FILTER_DEPENDENTS_ID && job.key) {
      this.boardFilters.setDependsOnFilter(job.key);
      this.notifications.info(`Filtering to tasks that depend on ${job.key}`);
      return;
    }

    let text = '';
    let label = '';
    if (ev.id === 'copy-name') { text = job.title || job.id; label = 'Name'; }
    else if (ev.id === 'copy-id') { text = job.id; label = 'ID'; }
    else if (ev.id === 'copy-key' && job.key) { text = job.key; label = 'Key'; }
    if (text) {
      copyTextToClipboard(text).then(ok => {
        if (ok) this.notifications.success(`${label} copied`);
      });
    }
  }

}
