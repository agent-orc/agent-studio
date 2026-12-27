import { NotificationService } from '@studio/ui/services/notification.service';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { ChangeDetectionStrategy, Component, OnChanges, OnDestroy, OnInit, SimpleChanges, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule, type NgModel } from '@angular/forms';
import { Subscription, type Observable } from 'rxjs';
import { TaskService } from '../../../../services/task.service';
import { TASK_REFERENCE_CHAT_PROVIDER } from '../../../../services/task-reference-chat.provider';
import { setVisibleInterval, clearVisibleInterval, VisibleIntervalHandle } from '../../../../utils/visible-interval';
import type { PostMergeCoverage, ProjectQueueHealth, ProjectSnapshot, RunnerStatus, TestingStrategy, TestingStrategyOption } from '../../../../models/task.model';
import { CLI_TYPES, type CliType } from '../../../../models/task.model';
import { cliTypeLabel, cliTypeIcon } from '../../../../services/format.util';
import type { OrchestratorLogEntry, OrchestratorSession } from '../../../../features/orchestrator';
import { CliCatalogStore } from '../../../cli';
import { TokenSummaryBlockComponent } from '../../../../features/tokens/lazy';
import { GlobalOrchestratorCardComponent } from '../../../../features/orchestrator/lazy';
import { ProjectArchitectureSectionComponent } from '../project-architecture-section/project-architecture-section';
import { ProjectDriftSectionComponent } from '../project-drift-section/project-drift-section';
import { ProjectDriftOverviewSectionComponent } from '../project-drift-overview-section/project-drift-overview-section';
import { ProjectSupervisorSectionComponent } from '../project-supervisor-section/project-supervisor-section';
import { ProjectMetaCycleSectionComponent } from '../project-meta-cycle-section/project-meta-cycle-section';
import { ProjectAnalysisReportsSectionComponent } from '../project-analysis-reports-section/project-analysis-reports-section';
import { ProjectWorkspaceSectionComponent } from '../project-workspace-section/project-workspace-section';
import { AutonomySliderComponent } from '../autonomy-slider/autonomy-slider';
import { AnalysisReport } from '../../../../models/analysis-report.model';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { ProjectWorkflowSectionComponent } from '../project-workflow-section/project-workflow-section';
import { ProjectCliEnvironmentSectionComponent } from '../project-cli-environment-section/project-cli-environment-section';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { IconComponent } from '../../../../components/icon/icon.component';

/**
 * Live pending decision chip (AGT-3403): a blocked agent is blocked right now
 * (danger); any other pending decision (`needs-input`) is a question waiting
 * on an operator step (warning), matching the banner's "asking" wording.
 */
export function liveDecisionTone(kind: string): StatusTone {
  return kind === 'blocked' ? 'danger' : 'warning';
}
interface ProjectSettingsRow {
  autoCommit: boolean;
  crashRecoveryEnabled: boolean;
  automaticFailureContinuationsEnabled: boolean;
  maxDeliveredReviewRounds: number;
  maxAutoReissueAttempts: number;
  autoPushStrategy: AutoPushStrategy;
  runnerMode: string | null;
  orchestratorModel: string | null;
  /** AGT-2839: project override; null inherits the safe default. */
  integrationGateReviewReuse: boolean | null;
  /** AGT-2839: the value the integration gate actually applies. */
  integrationGateReviewReuseEffective: boolean;
  maxReviewConcernRounds: number;
  scopedReviewAfterFinding: boolean;
  scopedReviewMaximumDeltaFiles: number;
  /** AGT-3965: effective testing.strategy; a project without a stored value is fast. */
  testingStrategy: TestingStrategy;
  /** AGT-3965: whether develop gets the post-merge runs fast and balanced rely on. */
  postMergeCoverage: PostMergeCoverage | null;
}

const DEFAULT_SETTINGS: ProjectSettingsRow = {
  autoCommit: false,
  crashRecoveryEnabled: true,
  automaticFailureContinuationsEnabled: true,
  maxDeliveredReviewRounds: 4,
  maxAutoReissueAttempts: 2,
  autoPushStrategy: 'always-immediate',
  runnerMode: null,
  orchestratorModel: null,
  integrationGateReviewReuse: null,
  integrationGateReviewReuseEffective: false,
  maxReviewConcernRounds: 1,
  scopedReviewAfterFinding: true,
  scopedReviewMaximumDeltaFiles: 20,
  testingStrategy: 'fast',
  postMergeCoverage: null,
};

const SETTINGS_LABELS = {
  autoCommit: 'Auto-commit',
  crashRecoveryEnabled: 'Crash recovery',
  automaticFailureContinuationsEnabled: 'Failure continuations',
  reviewRoundBudgets: 'Review budgets',
  autoPushStrategy: 'Auto-push',
  runnerMode: 'Runner mode',
  orchestratorModel: 'Orchestrator model',
  integrationGateReviewReuse: 'Integration gate reuse',
  reviewFollowUp: 'Review follow-up',
  testingStrategy: 'The testing strategy',
};
type SettingsWrite = keyof typeof SETTINGS_LABELS;

type NumericSetting = 'maxDeliveredReviewRounds' | 'maxAutoReissueAttempts'
  | 'maxReviewConcernRounds' | 'scopedReviewMaximumDeltaFiles';

/** AGT-3965: shown until the snapshot names the strategies; the backend owns the sentences. */
const DEFAULT_TESTING_STRATEGIES: readonly TestingStrategyOption[] =
  (['fast', 'balanced', 'strict'] as const).map(id => ({ id, sentence: '', isDefault: id === 'fast' }));

function testingStrategyLabel(id: TestingStrategy): string {
  return id === 'fast' ? 'Fast' : id === 'balanced' ? 'Balanced' : 'Strict';
}

/** Bound value of the integration-gate reuse select. */
type IntegrationGateReuseChoice = 'inherit' | 'enabled' | 'disabled';

type AutoPushStrategy = 'never' | 'on-completed' | 'always-immediate';

export type ProjectDetailView =
  | 'overview'
  | 'jobs'
  | 'settings'
  // Nav-rebuild step 2 (T5b): sections that used to live inside the 'settings'
  // view now render under their own view so the project-shell rails (Workflow)
  // and the workspace Admin → CLI & Modelle surface can mount them unchanged.
  // Same controls, same backend writes — only the mount location moved.
  | 'workflow'
  | 'cli'
  | 'orchestrator'
  | 'activity'
  | 'architecture'
  | 'drift'
  | 'observability';

/**
 * Project detail panel: name + paths, runner mode toggle, orchestrator
 * model selector, auto-commit toggle, job-state counts, and the most recent
 * orchestrator entries with token totals. Mounted as an overlay panel from
 * the project-tabs settings button.
 *
 * The visible panel polls every five seconds to reflect backend changes.
 */
@Component({
  selector: 'app-project-detail',
  standalone: true,
  providers: [TASK_REFERENCE_CHAT_PROVIDER],
  imports: [IconComponent, SegmentedControlComponent,
    FormsModule,
    TokenSummaryBlockComponent,
    GlobalOrchestratorCardComponent,
    ProjectArchitectureSectionComponent,
    ProjectDriftSectionComponent,
    ProjectDriftOverviewSectionComponent,
    ProjectSupervisorSectionComponent,
    ProjectMetaCycleSectionComponent,
    ProjectAnalysisReportsSectionComponent,
    ProjectWorkspaceSectionComponent,
    ProjectWorkflowSectionComponent,
    ProjectCliEnvironmentSectionComponent,
    AutonomySliderComponent,
    TooltipDirective,
    StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-detail.html',
  styleUrl: './project-detail.scss'
})
export class ProjectDetailComponent implements OnChanges, OnInit, OnDestroy {
  readonly projectName = input.required<string>();
  private readonly notifications = inject(NotificationService);
  readonly settingsTopic = input<'all' | 'general' | 'agents' | 'execution' | 'review'>('all');
  readonly view = input<ProjectDetailView>('overview');
  readonly openFeed = output<string>();
  readonly openReport = output<AnalysisReport>();
  readonly liveDecisionTone = liveDecisionTone;

  private readonly jobService = inject(TaskService);
  private readonly cliCatalog = inject(CliCatalogStore);

  readonly settings = signal<ProjectSettingsRow | null>(null);
  readonly integrationBranch = signal<string | null>(null);
  readonly runnerStatus = signal<RunnerStatus | null>(null);
  readonly recentEntries = signal<OrchestratorLogEntry[]>([]);
  readonly orchSession = signal<OrchestratorSession | null>(null);
  readonly projectPaths = signal<{ path: string; rootPath: string | null; repositoryPath: string | null } | null>(null);
  readonly pendingDecisions = signal<readonly { jobId: string; title: string; reason: string | null }[]>([]);
  readonly queueHealth = signal<ProjectQueueHealth | null>(null);
  readonly queueRepairBusy = signal(false);
  readonly queueRepairMessage = signal<string | null>(null);

  readonly livePendingDecisions = signal<readonly { jobId: string; title: string; kind: string; reason: string | null; detectedAt: string }[]>([]);
  readonly liveReplyDrafts: Record<string, string> = {};
  readonly liveReplySending: Record<string, boolean> = {};
  readonly liveReplyErrors: Record<string, string | null> = {};

  private readonly pendingSettings = signal<Partial<Record<SettingsWrite, Partial<ProjectSettingsRow>>>>({});
  private readonly numericDrafts = signal<Partial<Record<NumericSetting, {
    initialValue: number;
    value: number | null;
  }>>>({});
  private readonly settingsErrors = signal<Partial<Record<SettingsWrite, string>>>({});
  readonly displayedSettings = computed<ProjectSettingsRow>(() => Object.assign(
    { ...DEFAULT_SETTINGS, ...this.settings() }, ...Object.values(this.pendingSettings()),
  ));
  readonly integrationGateReuseDraft = computed<IntegrationGateReuseChoice>(() => {
    const enabled = this.displayedSettings().integrationGateReviewReuse;
    return enabled === null ? 'inherit' : enabled ? 'enabled' : 'disabled';
  });

  // Per-CLI permission/sandbox mode (YOLO default). One row per CLI shows the
  // effective mode + where it came from (project override / global config /
  // platform default), with a dropdown to override and a reset-to-default.
  // Defaults to YOLO so orchestrated pipeline runs never hang on a prompt.
  readonly cliTypes = CLI_TYPES;
  readonly cliModeResolved = signal<Record<string, { mode: string; source: string; args: string[] }>>({});
  readonly cliModeAvailable = signal<readonly string[]>(['yolo', 'workspace-write', 'read-only', 'custom']);
  /** Bound select value per CLI; mirrors the resolved effective mode until the operator picks one. */
  readonly cliModeDraft: Record<string, string> = {};
  /** Per-CLI write in flight; disables that row's controls until the PUT resolves. */
  readonly cliModeBusy: Record<string, boolean> = {};

  readonly cliModeMeta: Record<string, { label: string; hint: string }> = {
    'yolo': { label: 'YOLO', hint: 'Maximum autonomy — skips every permission/sandbox prompt. Default for agent-orchestrated runs.' },
    'workspace-write': { label: 'Workspace-Write', hint: 'Agent may write inside the workspace but is sandboxed from the wider system.' },
    'read-only': { label: 'Read-only', hint: 'Agent may read and plan but not write (plan-mode for Claude, read-only sandbox for Codex).' },
    'custom': { label: 'Custom', hint: 'Inject no permission flags — the CLI obeys whatever its own config files dictate.' },
  };
  readonly cliSourceMeta: Record<string, { label: string; hint: string }> = {
    'project': { label: 'project override', hint: 'Set explicitly for this project — overrides global config and the platform default.' },
    'global': { label: 'global config', hint: 'Inherited from the CLI’s own global config file (e.g. ~/.codex/config.toml).' },
    'default': { label: 'platform default', hint: 'Platform default (YOLO) — no project override and no global config detected.' },
  };

  cliModeLabel(mode: string | null | undefined) { return this.cliModeMeta[mode ?? '']?.label ?? mode ?? ''; }
  cliModeHint(mode: string | null | undefined) { return this.cliModeMeta[mode ?? '']?.hint ?? ''; }
  cliSourceLabel(source: string | null | undefined) { return this.cliSourceMeta[source ?? '']?.label ?? source ?? ''; }
  cliSourceHint(source: string | null | undefined) { return this.cliSourceMeta[source ?? '']?.hint ?? ''; }

  /** One row per CLI: effective mode + source + the args the next spawn will inject. */
  readonly cliModeRows = computed(() => {
    const resolved = this.cliModeResolved();
    return this.cliTypes.map((cli) => {
      const r = resolved[cli];
      return {
        cliType: cli as string,
        label: cliTypeLabel(cli as CliType),
        icon: cliTypeIcon(cli as CliType),
        mode: r?.mode ?? 'yolo',
        source: r?.source ?? 'default',
        args: r?.args ?? [],
      };
    });
  });

  readonly cliEnvironmentModeRows = computed(() => this.cliModeRows().map(row => ({
    cliType: row.cliType,
    mode: row.mode,
    source: this.cliSourceLabel(row.source),
  })));

  // T1b / ASS-1742: per-project CLI context mode (clean isolated home vs the
  // operator's shared global state). Default CLEAN for reproducible coding
  // runs. Shared-only CLIs (Copilot, Gemini) render the dropdown disabled and
  // pinned to shared since they expose no config-home redirect.
  readonly cliContextModeResolved = signal<Record<string, { mode: string; source: string; supported: boolean }>>({});
  readonly cliContextModeAvailable = signal<readonly string[]>(['clean', 'shared']);
  /** Bound select value per CLI; mirrors the resolved effective context mode. */
  readonly cliContextModeDraft: Record<string, string> = {};
  /** Per-CLI write in flight; disables that row's controls until the PUT resolves. */
  readonly cliContextModeBusy: Record<string, boolean> = {};

  readonly cliContextModeMeta: Record<string, { label: string; hint: string }> = {
    'clean': { label: 'Clean', hint: 'Isolierter Per-Run-Home: der Run sieht nur Prompt + versionierte Repo-Dateien — reproduzierbar, ohne alte Session-/Memory-Reste.' },
    'shared': { label: 'Shared', hint: 'Der globale CLI-Zustand des Operators (Session-Historie, Memory, Settings). Nur bewusst waehlen.' },
  };
  readonly cliContextSourceMeta: Record<string, { label: string; hint: string }> = {
    'project': { label: 'project override', hint: 'Explizit fuer dieses Projekt gesetzt — ueberschreibt den Plattform-Default.' },
    'default': { label: 'platform default', hint: 'Plattform-Default (clean) — kein Projekt-Override gesetzt.' },
  };

  cliContextModeLabel(mode: string | null | undefined) { return this.cliContextModeMeta[mode ?? '']?.label ?? mode ?? ''; }
  cliContextModeHint(mode: string | null | undefined) { return this.cliContextModeMeta[mode ?? '']?.hint ?? ''; }
  cliContextSourceLabel(source: string | null | undefined) { return this.cliContextSourceMeta[source ?? '']?.label ?? source ?? ''; }
  cliContextSourceHint(source: string | null | undefined) { return this.cliContextSourceMeta[source ?? '']?.hint ?? ''; }

  /** One row per CLI: effective context mode + source + whether clean is actually supported. */
  readonly cliContextModeRows = computed(() => {
    const resolved = this.cliContextModeResolved();
    return this.cliTypes.map((cli) => {
      const r = resolved[cli];
      return {
        cliType: cli as string,
        label: cliTypeLabel(cli as CliType),
        icon: cliTypeIcon(cli as CliType),
        mode: r?.mode ?? 'clean',
        source: r?.source ?? 'default',
        supported: r?.supported ?? false,
      };
    });
  });

  readonly cliEnvironmentContextModeRows = computed(() => this.cliContextModeRows().map(row => ({
    cliType: row.cliType,
    mode: row.mode,
    source: this.cliContextSourceLabel(row.source),
    supported: row.supported,
  })));

  /**
   * Mode buttons. The four runner modes are: manual (off), auto-single
   * (run one then revert), auto-continuous (run all ready), paused
   * (deny auto-pickup but keep state). Click sends a PUT and refreshes.
   */
  readonly modes: readonly { id: string; label: string; tooltip: string }[] = [
    { id: 'manual', label: 'Manual', tooltip: 'Auto-pickup off; user starts each task.' },
    { id: 'auto-single', label: 'Auto · single', tooltip: 'Pick up the next ready task once, then revert to manual.' },
    { id: 'auto-continuous', label: 'Auto · continuous', tooltip: 'Pick up ready tasks continuously.' },
    { id: 'paused', label: 'Paused', tooltip: 'Hold all auto-pickup; manual starts still allowed.' }
  ];

  readonly orchModelOptions = computed(() => [
    { id: '', label: 'Default' },
    ...this.cliCatalog.modelsFor('claude')
      .filter(model => model.available !== false)
      .map(model => ({ id: model.id, label: model.isDefault ? `Default (${model.label})` : model.label })),
  ]);
  readonly autoPushOptions: readonly { id: AutoPushStrategy; label: string; tooltip: string; isDefault?: boolean }[] = [
    {
      id: 'never',
      label: 'Never',
      tooltip: 'Do not push automatically; the operator pushes manually.'
    },
    {
      id: 'on-completed',
      label: 'On completed',
      tooltip: 'Push only after the job commit reaches 6-completed, after review.'
    },
    {
      id: 'always-immediate',
      label: 'Immediate',
      tooltip: 'Default. Push every platform-owned commit immediately; failures retry in the background.',
      isDefault: true
    }
  ];
  readonly segmentedModes = this.modes.map(m => ({ value: m.id, label: m.label, tooltip: m.tooltip, testid: 'project-detail-mode-' + m.id }));
  /** AGT-3965: the strategies and their sentences, from the snapshot. */
  readonly testingStrategies = signal(DEFAULT_TESTING_STRATEGIES);
  readonly segmentedTestingStrategyOptions = computed(() => this.testingStrategies().map(option => ({
    value: option.id,
    label: testingStrategyLabel(option.id) + (option.isDefault ? ' (default)' : ''),
    tooltip: option.sentence || undefined,
    testid: 'project-detail-testing-strategy-' + option.id,
  })));
  readonly testingStrategyLabel = testingStrategyLabel;

  readonly segmentedAutoPushOptions = this.autoPushOptions.map(opt => ({ value: opt.id, label: opt.label + (opt.isDefault ? ' (default)' : ''), tooltip: opt.tooltip, testid: 'project-detail-auto-push-' + opt.id }));

  readonly effectiveMode = computed(() => this.displayedSettings().runnerMode ?? 'manual');

  readonly modeHint = computed(() => {
    switch (this.effectiveMode()) {
      case 'auto-continuous':
        return 'Auto-pickup is running. The runner will pick up the next ready task as soon as the current one finishes.';
      case 'auto-single':
        return 'After the next pickup, the runner reverts to Manual.';
      case 'paused':
        return 'Auto-pickup is held. Manual starts still work.';
      default:
        return 'No auto-pickup. You start each task manually.';
    }
  });

  readonly paths = computed(() => {
    return this.projectPaths() ?? {
      path: this.projectName(),
      rootPath: '',
      repositoryPath: ''
    };
  });

  readonly activeRunner = computed(() => this.runnerStatus()?.projects?.[this.projectName()] ?? null);

  queueHealthLabel(health: ProjectQueueHealth, emptyLabel: string, noun: string): string {
    if (health.issueCount === 0) return emptyLabel;
    return `${health.issueCount} ${noun}${health.issueCount === 1 ? '' : 's'}`;
  }

  readonly tokenTotalLabel = computed(() => {
    const entries = this.recentEntries();
    let input = 0, output = 0, count = 0;
    for (const e of entries) {
      if (!e.tokenUsage) continue;
      input += e.tokenUsage.inputTokens;
      output += e.tokenUsage.outputTokens;
      count++;
    }
    if (count === 0) return `${entries.length} entries; no orchestrator LLM calls yet.`;
    return `${entries.length} entries; ${count} orchestrator LLM call${count === 1 ? '' : 's'}: ↑${input.toLocaleString('en-US')} / ↓${output.toLocaleString('en-US')} tokens.`;
  });

  private pollTimer: VisibleIntervalHandle | null = null;
  private projectScope = new Subscription();
  private snapshotRead?: Subscription;
  private snapshotGeneration = 0;

  ngOnChanges(changes: SimpleChanges): void {
    const projectChange = changes['projectName'];
    if (!projectChange) return;

    if (!projectChange.firstChange) {
      this.cancelSnapshot();
      this.projectScope.unsubscribe();
      this.projectScope = new Subscription();
      this.resetProjectState();
    }
    if (!this.projectName()) return;
    this.refreshSnapshot();
    this.refreshCliModes();
    this.refreshCliContextModes();
  }

  ngOnInit(): void {
    this.cliCatalog.ensure('claude').subscribe({ error: () => void 0 });
    this.pollTimer = setVisibleInterval(() => this.refreshSnapshot(), 5_000);
  }

  ngOnDestroy(): void {
    clearVisibleInterval(this.pollTimer);
    this.cancelSnapshot();
    this.projectScope.unsubscribe();
  }

  private resetProjectState(): void {
    this.settings.set(null);
    this.pendingSettings.set({});
    this.numericDrafts.set({});
    this.settingsErrors.set({});
    this.testingStrategies.set(DEFAULT_TESTING_STRATEGIES);
    this.integrationBranch.set(null);
    this.runnerStatus.set(null);
    this.recentEntries.set([]);
    this.orchSession.set(null);
    this.projectPaths.set(null);
    this.pendingDecisions.set([]);
    this.livePendingDecisions.set([]);
    this.queueHealth.set(null);
    this.queueRepairBusy.set(false);
    this.queueRepairMessage.set(null);
    this.cliModeResolved.set({});
    this.cliContextModeResolved.set({});
    for (const cli of this.cliTypes) {
      delete this.cliModeDraft[cli];
      delete this.cliModeBusy[cli];
      delete this.cliContextModeDraft[cli];
      delete this.cliContextModeBusy[cli];
    }
    for (const jobId of Object.keys(this.liveReplyDrafts)) {
      delete this.liveReplyDrafts[jobId];
      delete this.liveReplySending[jobId];
      delete this.liveReplyErrors[jobId];
    }
  }

  private cancelSnapshot(): void {
    this.snapshotGeneration++;
    this.snapshotRead?.unsubscribe();
    this.snapshotRead = undefined;
  }

  private refreshSnapshot(replace = false): void {
    if (this.projectScope.closed || Object.keys(this.pendingSettings()).length) return;
    if (replace) this.cancelSnapshot();
    if (this.snapshotRead && !this.snapshotRead.closed) return;

    const project = this.projectName();
    if (!project) return;
    const generation = ++this.snapshotGeneration;
    this.snapshotRead = this.jobService.getProjectSnapshot(project).subscribe({
      next: snap => {
        if (generation !== this.snapshotGeneration || project !== this.projectName()) return;
        if (snap.project && snap.project !== project) return;
        this.applySnapshot(project, snap);
      },
      error: () => { /* Keep the last confirmed snapshot. */ },
    });
  }

  private applySnapshot(project: string, snap: ProjectSnapshot): void {
    const saved = snap.settings;
    this.integrationBranch.set(saved.integrationBranch?.trim() || null);
    this.settings.set({
      autoCommit: saved.autoCommit ?? DEFAULT_SETTINGS.autoCommit,
      crashRecoveryEnabled: saved.crashRecoveryEnabled ?? DEFAULT_SETTINGS.crashRecoveryEnabled,
      automaticFailureContinuationsEnabled:
        saved.automaticFailureContinuationsEnabled ?? DEFAULT_SETTINGS.automaticFailureContinuationsEnabled,
      maxDeliveredReviewRounds: saved.maxDeliveredReviewRounds ?? DEFAULT_SETTINGS.maxDeliveredReviewRounds,
      maxAutoReissueAttempts: saved.maxAutoReissueAttempts ?? DEFAULT_SETTINGS.maxAutoReissueAttempts,
      autoPushStrategy: saved.autoPushStrategy ?? DEFAULT_SETTINGS.autoPushStrategy,
      runnerMode: snap.runnerStatus?.mode ?? saved.runnerMode ?? null,
      orchestratorModel: saved.orchestratorModel ?? null,
      integrationGateReviewReuse: saved.integrationGateReviewReuse ?? null,
      integrationGateReviewReuseEffective: saved.integrationGateReviewReuseEffective ?? false,
      maxReviewConcernRounds: saved.maxReviewConcernRounds ?? DEFAULT_SETTINGS.maxReviewConcernRounds,
      scopedReviewAfterFinding: saved.scopedReviewAfterFinding ?? DEFAULT_SETTINGS.scopedReviewAfterFinding,
      scopedReviewMaximumDeltaFiles:
        saved.scopedReviewMaximumDeltaFiles ?? DEFAULT_SETTINGS.scopedReviewMaximumDeltaFiles,
      testingStrategy: saved.testingStrategy ?? DEFAULT_SETTINGS.testingStrategy,
      postMergeCoverage: saved.postMergeCoverage ?? null,
    });
    if (saved.testingStrategies?.length) this.testingStrategies.set(saved.testingStrategies);

    this.runnerStatus.set(snap.runnerStatus ? { projects: { [project]: snap.runnerStatus } } : null);
    this.recentEntries.set(snap.orchestratorLogTail ?? []);
    this.orchSession.set(snap.orchestratorSession ?? null);
    this.projectPaths.set(snap.paths ?? null);
    this.pendingDecisions.set(snap.reviewDecisionsPending ?? []);
    this.livePendingDecisions.set(snap.runnerPendingDecisions ?? []);
    this.queueHealth.set(snap.queueHealth ?? null);
  }

  /**
   * Send a reply to a live decision sentinel through the existing
   * /api/tasks/{jobId}/continue endpoint with mode 'steer'. The sentinel
   * resolves on the backend's next tick (the [user] log line cancels it),
   * which clears the banner without an explicit dismiss.
   */
  sendLiveDecisionReply(jobId: string): void {
    const text = (this.liveReplyDrafts[jobId] ?? '').trim();
    if (!text) return;
    const scope = this.projectScope;
    const draft = this.liveReplyDrafts[jobId];
    this.liveReplySending[jobId] = true;
    this.liveReplyErrors[jobId] = null;
    this.jobService.continueJob(jobId, text, undefined, undefined, undefined, undefined, 'steer').subscribe({
      next: () => {
        if (scope.closed) return;
        if (this.liveReplyDrafts[jobId] === draft) this.liveReplyDrafts[jobId] = '';
        this.liveReplySending[jobId] = false;
        // Optimistically clear the banner; the next refresh tick will
        // re-confirm from the backend.
        this.livePendingDecisions.set(
          this.livePendingDecisions().filter(p => p.jobId !== jobId)
        );
        this.refreshSnapshot(true);
      },
      error: (err) => {
        if (scope.closed) return;
        this.liveReplySending[jobId] = false;
        this.liveReplyErrors[jobId] = err?.error?.error || err?.message || 'Failed to send reply.';
      }
    });
  }

  settingsDisabled(key: SettingsWrite): boolean {
    return !this.settings() || !!this.pendingSettings()[key];
  }

  settingsError(key: SettingsWrite): string | undefined {
    return this.settingsErrors()[key];
  }

  private saveSettings<T>(
    key: SettingsWrite,
    values: Partial<ProjectSettingsRow>,
    write: Observable<T>,
    options?: { confirm?: (response: T) => Partial<ProjectSettingsRow>; rollback?: () => void },
  ): void {
    if (this.settingsDisabled(key)) return;

    const scope = this.projectScope;
    const project = this.projectName();
    this.cancelSnapshot();
    this.pendingSettings.update(pending => ({ ...pending, [key]: values }));
    this.settingsErrors.update(errors => ({ ...errors, [key]: undefined }));

    const finish = () => {
      this.pendingSettings.update(pending => {
        const remaining = { ...pending };
        delete remaining[key];
        return remaining;
      });
      this.refreshSnapshot();
    };

    write.subscribe({
      next: response => {
        if (scope.closed || project !== this.projectName()) return;
        // The write confirms only the fields it owns. The next read refreshes
        // derived and unrelated fields once all settings writes have settled.
        this.settings.update(saved => ({ ...DEFAULT_SETTINGS, ...saved, ...values, ...options?.confirm?.(response) }));
        if (this.view() === 'settings') this.notifications.success(SETTINGS_LABELS[key] + ' saved.');
        finish();
      },
      error: err => {
        if (scope.closed || project !== this.projectName()) return;
        const detail = err?.error?.error;
        const message = key === 'testingStrategy' && err?.status === 403
          ? 'Only the Owner or an Admin of this project can change the testing strategy.'
          : `${SETTINGS_LABELS[key]} could not be saved.${typeof detail === 'string' && detail ? ' ' + detail : ''}`;
        this.settingsErrors.update(errors => ({ ...errors, [key]: message }));
        options?.rollback?.();
        finish();
      },
    });
  }

  private restoreControl(control: NgModel, value: unknown): void {
    // Restore the view even if the response arrives before Angular renders
    // the pending value, when the bound model has not changed yet.
    control.control.setValue(value, { emitViewToModelChange: false });
  }

  setMode(mode: string): void {
    this.saveSettings('runnerMode', { runnerMode: mode }, this.jobService.setRunnerMode(this.projectName(), mode), {
      // A deferred change returns the mode that is still active.
      confirm: response => ({ runnerMode: (response as { mode?: string } | null)?.mode ?? mode }),
    });
  }

  onAutoCommitChange(autoCommit: boolean, control: NgModel): void {
    const confirmed = this.displayedSettings().autoCommit;
    this.saveSettings('autoCommit', { autoCommit }, this.jobService.setProjectAutoCommit(this.projectName(), autoCommit), {
      rollback: () => this.restoreControl(control, confirmed),
    });
  }

  onCrashRecoveryChange(crashRecoveryEnabled: boolean, control: NgModel): void {
    const confirmed = this.displayedSettings().crashRecoveryEnabled;
    this.saveSettings('crashRecoveryEnabled', { crashRecoveryEnabled },
      this.jobService.setProjectCrashRecovery(this.projectName(), crashRecoveryEnabled), {
        rollback: () => this.restoreControl(control, confirmed),
      });
  }

  onAutomaticFailureContinuationsChange(automaticFailureContinuationsEnabled: boolean, control: NgModel): void {
    const confirmed = this.displayedSettings().automaticFailureContinuationsEnabled;
    this.saveSettings('automaticFailureContinuationsEnabled', { automaticFailureContinuationsEnabled },
      this.jobService.setProjectAutomaticFailureContinuations(this.projectName(), automaticFailureContinuationsEnabled), {
        rollback: () => this.restoreControl(control, confirmed),
      });
  }

  numberDraft(key: NumericSetting): number | null {
    const draft = this.numericDrafts()[key];
    return draft ? draft.value : this.displayedSettings()[key];
  }

  editNumber(key: NumericSetting, value: number | null): void {
    this.numericDrafts.update(drafts => ({
      ...drafts,
      [key]: { initialValue: drafts[key]?.initialValue ?? this.displayedSettings()[key], value },
    }));
  }

  discardUnchangedNumber(key: NumericSetting): boolean {
    const draft = this.numericDrafts()[key];
    if (!draft || draft.value !== draft.initialValue) return false;

    this.clearNumericDraft(key);
    return true;
  }

  private clearNumericDraft(key: NumericSetting): void {
    this.numericDrafts.update(drafts => {
      const remaining = { ...drafts };
      delete remaining[key];
      return remaining;
    });
  }

  saveNumber(key: NumericSetting, event: Event, control: NgModel): void {
    if (this.discardUnchangedNumber(key)) return;

    const budget = key === 'maxDeliveredReviewRounds' || key === 'maxAutoReissueAttempts';
    if (this.settingsDisabled(budget ? 'reviewRoundBudgets' : 'reviewFollowUp')) return;

    const input = event.target as HTMLInputElement;
    const value = Math.max(Number(input.min), Math.min(Number(input.max), Math.trunc(Number(input.value))));
    const confirmed = this.displayedSettings()[key];
    this.clearNumericDraft(key);
    this.restoreControl(control, value);
    const options = { rollback: () => this.restoreControl(control, confirmed) };

    if (budget) {
      const saved = this.displayedSettings();
      const rounds = key === 'maxDeliveredReviewRounds' ? value : saved.maxDeliveredReviewRounds;
      const reissues = key === 'maxAutoReissueAttempts' ? value : saved.maxAutoReissueAttempts;
      this.saveSettings('reviewRoundBudgets', { [key]: value },
        this.jobService.setProjectReviewRoundBudgets(this.projectName(), rounds, reissues), options);
    } else {
      this.saveReviewFollowUp({ [key]: value }, options.rollback);
    }
  }

  setAutoPushStrategy(autoPushStrategy: AutoPushStrategy): void {
    if (this.displayedSettings().autoPushStrategy === autoPushStrategy) return;
    this.saveSettings('autoPushStrategy', { autoPushStrategy },
      this.jobService.setProjectAutoPushStrategy(this.projectName(), autoPushStrategy));
  }

  /** AGT-2839: Inherit clears the project override. */
  onIntegrationGateReuseChange(choice: IntegrationGateReuseChoice, control: NgModel): void {
    const enabled = choice === 'inherit' ? null : choice === 'enabled';
    const confirmed = this.integrationGateReuseDraft();
    this.saveSettings('integrationGateReviewReuse', { integrationGateReviewReuse: enabled },
      this.jobService.setProjectIntegrationGateReviewReuse(this.projectName(), enabled), {
        confirm: response => response,
        rollback: () => this.restoreControl(control, confirmed),
      });
  }

  /** The Owner and project Admins can change the strategy; the server checks the project permission. */
  setTestingStrategy(testingStrategy: TestingStrategy): void {
    if (testingStrategy === this.settings()?.testingStrategy && !this.settingsError('testingStrategy')) return;
    this.saveSettings('testingStrategy', { testingStrategy },
      this.jobService.setProjectTestingStrategy(this.projectName(), testingStrategy), {
        confirm: response => ({
          testingStrategy: response?.strategy ?? testingStrategy,
          postMergeCoverage: response?.postMergeCoverage ?? null,
        }),
      });
  }

  onScopedReviewChange(scopedReviewAfterFinding: boolean, control: NgModel): void {
    const confirmed = this.displayedSettings().scopedReviewAfterFinding;
    this.saveReviewFollowUp({ scopedReviewAfterFinding }, () => this.restoreControl(control, confirmed));
  }

  private saveReviewFollowUp(
    values: Partial<Pick<ProjectSettingsRow, 'maxReviewConcernRounds' | 'scopedReviewAfterFinding'
      | 'scopedReviewMaximumDeltaFiles'>>,
    rollback: () => void,
  ): void {
    const { maxReviewConcernRounds, scopedReviewAfterFinding, scopedReviewMaximumDeltaFiles } = {
      ...this.displayedSettings(), ...values,
    };
    this.saveSettings('reviewFollowUp', values, this.jobService.setProjectReviewFollowUp(
      this.projectName(), maxReviewConcernRounds, scopedReviewAfterFinding, scopedReviewMaximumDeltaFiles,
    ), { rollback });
  }

  onOrchModelChange(value: string, control: NgModel): void {
    const orchestratorModel = value.trim() || null;
    const confirmed = this.displayedSettings().orchestratorModel ?? '';
    this.saveSettings('orchestratorModel', { orchestratorModel },
      this.jobService.setProjectOrchestratorModel(this.projectName(), orchestratorModel), {
        rollback: () => this.restoreControl(control, confirmed),
      });
  }

  /**
   * Read the resolved per-CLI permission modes for this project. Fills the
   * dropdown drafts from the effective mode so an un-overridden CLI shows its
   * global/default posture rather than a blank control. Runs on panel open
   * and after each write.
   */
  private refreshCliModes(): void {
    this.projectScope.add(this.jobService.getProjectCliModes(this.projectName()).subscribe({
      next: (res) => {
        this.cliModeResolved.set(res.resolved ?? {});
        if (res.available?.length) this.cliModeAvailable.set(res.available);
        for (const cli of this.cliTypes) {
          const resolved = res.resolved?.[cli]?.mode ?? 'yolo';
          if (this.cliModeDraft[cli] !== resolved) this.cliModeDraft[cli] = resolved;
        }
      },
      error: () => { /* keep last known modes */ }
    }));
  }

  /**
   * Persist one CLI's permission mode as a project override, then refresh the
   * resolved map. Takes effect on the next spawn without a backend restart.
   */
  onCliModeChange(cli: string): void {
    const mode = this.cliModeDraft[cli] ?? 'yolo';
    const scope = this.projectScope;
    this.cliModeBusy[cli] = true;
    this.jobService.setProjectCliMode(this.projectName(), cli, mode).subscribe({
      next: () => { if (scope.closed) return; this.cliModeBusy[cli] = false; this.refreshCliModes(); },
      error: () => { if (scope.closed) return; this.cliModeBusy[cli] = false; this.refreshCliModes(); }
    });
  }

  /** Clear a CLI's project override, reverting to global config / platform default. */
  resetCliMode(cli: string): void {
    const scope = this.projectScope;
    this.cliModeBusy[cli] = true;
    this.jobService.setProjectCliMode(this.projectName(), cli, '').subscribe({
      next: () => { if (scope.closed) return; this.cliModeBusy[cli] = false; this.refreshCliModes(); },
      error: () => { if (scope.closed) return; this.cliModeBusy[cli] = false; this.refreshCliModes(); }
    });
  }

  /**
   * T1b / ASS-1742: read the resolved per-CLI context modes for this project.
   * Fills the dropdown drafts from the effective mode (default CLEAN) so an
   * un-overridden CLI shows its platform posture rather than a blank control.
   */
  private refreshCliContextModes(): void {
    this.projectScope.add(this.jobService.getProjectCliContextModes(this.projectName()).subscribe({
      next: (res) => {
        this.cliContextModeResolved.set(res.resolved ?? {});
        if (res.available?.length) this.cliContextModeAvailable.set(res.available);
        for (const cli of this.cliTypes) {
          const resolved = res.resolved?.[cli]?.mode ?? 'clean';
          if (this.cliContextModeDraft[cli] !== resolved) this.cliContextModeDraft[cli] = resolved;
        }
      },
      error: () => { /* keep last known modes */ }
    }));
  }

  /**
   * Persist one CLI's context mode as a project override, then refresh the
   * resolved map. Takes effect on the next spawn without a backend restart.
   */
  onCliContextModeChange(cli: string): void {
    const mode = this.cliContextModeDraft[cli] ?? 'clean';
    const scope = this.projectScope;
    this.cliContextModeBusy[cli] = true;
    this.jobService.setProjectCliContextMode(this.projectName(), cli, mode).subscribe({
      next: () => { if (scope.closed) return; this.cliContextModeBusy[cli] = false; this.refreshCliContextModes(); },
      error: () => { if (scope.closed) return; this.cliContextModeBusy[cli] = false; this.refreshCliContextModes(); }
    });
  }

  /** Clear a CLI's context-mode project override, reverting to the platform default (CLEAN). */
  resetCliContextMode(cli: string): void {
    const scope = this.projectScope;
    this.cliContextModeBusy[cli] = true;
    this.jobService.setProjectCliContextMode(this.projectName(), cli, '').subscribe({
      next: () => { if (scope.closed) return; this.cliContextModeBusy[cli] = false; this.refreshCliContextModes(); },
      error: () => { if (scope.closed) return; this.cliContextModeBusy[cli] = false; this.refreshCliContextModes(); }
    });
  }

  repairQueueHealth(): void {
    if (this.queueRepairBusy()) return;
    const scope = this.projectScope;
    this.queueRepairBusy.set(true);
    this.queueRepairMessage.set(null);
    this.jobService.repairProjectQueueHealth(this.projectName()).subscribe({
      next: (res) => {
        if (scope.closed) return;
        this.queueRepairBusy.set(false);
        this.queueHealth.set(res.queueHealth);
        this.queueRepairMessage.set(`Archived ${res.moved.length} folder${res.moved.length === 1 ? '' : 's'}.`);
        this.refreshSnapshot(true);
      },
      error: (err) => {
        if (scope.closed) return;
        this.queueRepairBusy.set(false);
        this.queueRepairMessage.set(err?.error?.error || err?.message || 'Repair failed.');
      }
    });
  }

  formatTime(iso: string): string {
    if (!iso) return '';
    try {
      const d = new Date(iso);
      if (Number.isNaN(d.getTime())) return iso;
      return d.toLocaleString('en-US');
    } catch {
      return iso;
    }
  }
}
