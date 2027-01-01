import { finalize, Subscription } from 'rxjs';
import { ProjectSettingsReads } from '../../../../services/project-settings-reads.service';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { studioProjectSlug } from '../../../../core/navigation/studio-project-slug.util';
import { PROJECT_SETTINGS_TOPICS, projectSettingTopic, type ProjectSettingKey, type ProjectSettingsTopic } from '../../../../models/project-settings-topic.model';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { NotificationService } from '@studio/ui/services/notification.service';
import {
  ChangeDetectionStrategy, Component, OnInit, OnChanges, OnDestroy, SimpleChanges,
  computed, effect, inject, input, linkedSignal, signal, untracked,
} from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { AuthSessionState } from '../../../../services/auth.service';
import { ProjectDetailComponent } from '../project-detail/project-detail';
import { CliModelSelectorComponent } from '../../../../components/cli-model-selector';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { ClientDefaultsService } from '../../../../services/client-defaults.service';
import { QuotaApiService, type ProjectCliQuotaWaitPolicy } from '../../../../features/quota';
// Service-only direct import avoids evaluating the heavy shell component barrel,
// which closes a runtime cycle when Project Settings mounts in Project Hub.
import { WorkspaceOverlaysService } from '../../../../core/workspace/workspace-overlays.service';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { CLI_TYPES, type CliType } from '../../../../models/task.model';
import { cliTypeLabel } from '../../../../services/format.util';
import { WorkspaceOrchestratorSettingsService, type WorkspaceOrchestratorSettings } from '../../../../services/workspace-orchestrator-settings.service';
import { ExecutionAssignmentCardComponent } from '../execution-assignment-card/execution-assignment-card';
import { ParallelExecutionCardComponent } from '../parallel-execution-card/parallel-execution-card';
import { BriefCheckSettingsCardComponent } from '../brief-check-settings-card/brief-check-settings-card';
import { ProjectBasicsCardComponent } from '../project-basics-card/project-basics-card.component';
import { ProjectUrlsPanelComponent } from '../project-urls-panel/project-urls-panel.component';
import { ProjectBuildProfileNoticeComponent, type BuildProfileGateSummary } from '../project-build-profile-notice/project-build-profile-notice.component';
import { ProjectBuildProfileContradictionNoticeComponent } from '../project-build-profile-contradiction-notice/project-build-profile-contradiction-notice.component';
import { RetentionRulesTableComponent } from '../../../retention/components/retention-rules-table/retention-rules-table.component';
import { ProjectExecutionDefinitionComponent } from '../project-execution-definition/project-execution-definition';
import { BatchSettingsComponent } from '../../../batch-gate/batch-settings/batch-settings';
// By path, not the barrel: the editor renders only inside @defer (initial bundle budget).
import { WorkspaceQuotaComponent } from '../../../quota/components/workspace-quota/workspace-quota.component';
import { QualityStudioConnectionSettingsComponent } from '../quality-studio-connection-settings/quality-studio-connection-settings.component';
import { IncidentWebhookSettingsComponent } from '../incident-webhook-settings/incident-webhook-settings.component';
import { WorkloadTrustSettingsComponent } from '../workload-trust-settings/workload-trust-settings.component';
import { AcceptanceRailSettingsComponent } from '../acceptance-rail-settings/acceptance-rail-settings';
import { GreenDeployReleaseSettingsComponent } from '../green-deploy-release-settings/green-deploy-release-settings';
import { VoiceConversationSettingsComponent } from '../voice-conversation-settings/voice-conversation-settings';
import { DailyUpdateSettingsComponent } from '../daily-update-settings/daily-update-settings';
import { MorningRoundSpeechSettingsComponent } from '../morning-round-speech-settings/morning-round-speech-settings';
import { DeployClassSettingsComponent } from '../deploy-class-settings/deploy-class-settings';
import { ServerCheckoutNoticeComponent, ServerCheckoutStore } from '../../../server-checkout';
import { TeamSettingsCardComponent } from '../team-settings-card/team-settings-card';
const STORAGE_DEFAULT_CLI = 'defaultCliType';
const STORAGE_DEFAULT_MODEL_PREFIX = 'defaultModel:';
const STORAGE_DEFAULT_THINKING_PREFIX = 'defaultThinkingLevel:';
interface CapSummaryRow {
  cliType: CliType;
  label: string;
  windows: { windowLabel: string; capPct: number }[];
}
interface PendingWikiSave { id: string; confirmedBranch?: string }
interface ProjectSummaryLite {
  id: string;
  displayName: string;
  shortCode?: string;
  workspaceId: string;
  wikiSourceBranch?: string | null;
  repositoryUrl?: string | null;
}
interface WorkspaceListItemLite {
  id: string;
  displayName: string;
  projects?: ProjectSummaryLite[];
}
/** Project settings, including the live build-profile gate beside Project basics. */
@Component({
  selector: 'app-project-settings-panel',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    SettingGroupComponent,
    SettingRowComponent,
    StudioIconComponent,
    StatusIndicatorComponent,
    DeployClassSettingsComponent,
    AcceptanceRailSettingsComponent,
    GreenDeployReleaseSettingsComponent,
    VoiceConversationSettingsComponent,
    DailyUpdateSettingsComponent,
    MorningRoundSpeechSettingsComponent,
    ProjectDetailComponent,
    CliModelSelectorComponent,
    TooltipDirective,
    ExecutionAssignmentCardComponent,
    ParallelExecutionCardComponent,
    BriefCheckSettingsCardComponent,
    ProjectBasicsCardComponent,
    ProjectUrlsPanelComponent,
    ProjectBuildProfileNoticeComponent,
    ProjectBuildProfileContradictionNoticeComponent,
    ServerCheckoutNoticeComponent,
    RetentionRulesTableComponent,
    ProjectExecutionDefinitionComponent,
    BatchSettingsComponent,
    WorkspaceQuotaComponent,
    QualityStudioConnectionSettingsComponent,
    IncidentWebhookSettingsComponent,
    WorkloadTrustSettingsComponent,
    TeamSettingsCardComponent,
  ],
  templateUrl: './project-settings-panel.component.html',
  styleUrl: './project-settings-panel.component.scss',
})
export class ProjectSettingsPanelComponent implements OnInit, OnChanges, OnDestroy {
  readonly auth = inject(AuthSessionState);
  readonly projectName = input.required<string>();
  readonly section = input('settings');
  // Cancel reads on a switch. Writes finish against their original URL and check the project on return.
  private projectScope = new Subscription();
  private projectValue<T>(initial: T) {
    return linkedSignal({ source: this.projectName, computation: () => initial });
  }
  readonly locked = computed(() => {
    const status = this.auth.status();
    return status?.profile === 'public-demo-readonly' ||
      (status?.profile === 'networked' && ['viewer', 'contributor'].includes(status.user?.role ?? 'viewer'));
  });
  readonly integrationBranch = this.projectValue('');
  readonly pickupMode = this.projectValue('');
  readonly executionLocation = this.projectValue('');
  readonly localCodingAdmitted = this.projectValue<boolean | null>(null);
  readonly testingStrategy = this.projectValue('');
  readonly deployClass = this.projectValue('');
  readonly topicOptions = PROJECT_SETTINGS_TOPICS;
  /** The most important current value of each topic on the overview. */
  readonly topicValues = computed<Record<Exclude<ProjectSettingsTopic, 'settings'>, string>>(() => ({
    'settings/general': this.workspaceName() ? 'Workspace: ' + this.workspaceName() : 'No workspace',
    'settings/repository': this.repositoryUrl() ? (this.integrationBranch() || 'origin/HEAD') + ' · ' + this.repositoryUrl() : 'No repository URL',
    'settings/agents': [this.defaultCli(), this.defaultModel()].filter(Boolean).join(' · ') || 'No default agent',
    'settings/execution': 'Host: ' + (this.executionLocation() || 'local') + (this.pickupMode() ? ' · Pickup: ' + this.pickupMode() : ''),
    'settings/review': 'Testing strategy: ' + (this.testingStrategy() || 'fast'),
    'settings/deploy': this.deployClass() ? 'Deploy class ' + this.deployClass() : 'Deploy class not available',
  }));
  readonly overviewTopics = computed(() => PROJECT_SETTINGS_TOPICS.flatMap(topic =>
    topic.key === 'settings' ? [] : [{ ...topic, value: this.topicValues()[topic.key] }]));
  readonly topicTitle = computed(() => PROJECT_SETTINGS_TOPICS.find(topic => topic.key === this.section())?.label ?? 'Overview');
  readonly repositoryUrl = this.projectValue<string | null>(null);
  readonly shortCode = this.projectValue('');
  /** The values a project needs first; each row opens the field that changes it (AGT-5514). */
  readonly basics = computed<{ key: ProjectSettingKey; label: string; value: string }[]>(() => [
    { key: 'project-name', label: 'Name', value: this.projectName() },
    { key: 'short-code', label: 'Short code', value: this.shortCode() || 'Not set' },
    { key: 'project-workspace', label: 'Workspace', value: this.workspaceName() || 'No workspace' },
    { key: 'repository-url', label: 'Repository', value: this.repositoryUrl() || 'No repository' },
    { key: 'integration-branch', label: 'Integration branch', value: this.integrationBranch() || 'Default branch of the repository' },
    { key: 'execution-runner', label: 'Runner', value: !this.executionLocation() || this.executionLocation() === 'local'
      ? 'Local host' : this.executionLocation() },
  ]);
  readonly checkoutFolderMissing = computed(() => this.buildProfileGate()?.verifyDefinition?.state === 'checkout-missing');
  readonly setupItems = computed(() => {
    if (!this.projectId()) return [];
    const items: { key: ProjectSettingKey; label: string }[] = [];
    if (!this.repositoryUrl()) items.push({ key: 'repository-url', label: 'Repository URL' });
    // Without a URL the URL is the step; the checkout follows from it.
    else if (this.checkoutFolderMissing()) items.push({ key: 'server-checkout', label: 'Server checkout' });
    if (this.localCodingAdmitted() === false && (!this.executionLocation() || this.executionLocation() === 'local'))
      items.push({ key: 'execution-runner', label: 'Coding execution host' });
    if (this.buildProfileGate()?.verifyDefinition?.state === 'missing')
      items.push({ key: 'verify-definition', label: 'Verify commands' });
    return items;
  });
  readonly nextStep = computed(() => this.setupItems()[0]?.label ?? null);
  /** The checkout step carries its own action and progress instead of a link. */
  readonly checkoutOffered = computed(() => this.serverCheckout.viewFor(
    this.serverCheckout.projectFor({ id: this.projectId(), name: this.projectName() })) !== null);
  readonly settingTopic = projectSettingTopic;
  topicHref(section: string, settingKey?: string): string {
    return `#/projects/${studioProjectSlug(this.projectName())}/${section}${settingKey ? '?field=' + settingKey : ''}`;
  }
  openTopic(section: string, settingKey?: string, event?: MouseEvent): void {
    // A modified click keeps the browser's own link behavior.
    if (event && (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey)) return;
    event?.preventDefault();
    this.tabs.open({ kind: 'hub', projectName: this.projectName(), section, ...(settingKey ? { settingKey } : {}) });
  }
  openWorkspaceDefaults(): void {
    this.overlays.open('workspaces');
    this.tabs.open({ kind: 'workspace-settings' });
  }
  openGithub(): void {
    this.overlays.open('github');
    this.tabs.open({ kind: 'workspace-settings' });
  }
  private readonly clientDefaults = inject(ClientDefaultsService);
  private readonly quotaApi = inject(QuotaApiService);
  private readonly overlays = inject(WorkspaceOverlaysService);
  private readonly tabs = inject(StudioTabStateService);
  openReviewAspects(): void {
    this.tabs.open({ kind: 'hub', projectName: this.projectName(), section: 'pipeline' });
  }
  openRelease(): void {
    this.tabs.open({ kind: 'hub', projectName: this.projectName(), section: 'deploy' });
  }
  private readonly http = inject(HttpClient);
  private readonly settings = inject(ProjectSettingsReads);
  private readonly notifications = inject(NotificationService);
  private readonly serverCheckout = inject(ServerCheckoutStore);
  private readyCheckoutId: string | null = null;
  private readonly workspaceOrchestrator = inject(WorkspaceOrchestratorSettingsService);
  readonly projectId = this.projectValue<string | null>(null);
  readonly wikiSourceBranch = this.projectValue('');
  private readonly pendingWikiSaves = signal<readonly PendingWikiSave[]>([]);
  readonly wikiSourceSaving = computed(() => this.pendingWikiSaves().some(save => save.id === this.projectId()));
  readonly wikiSourceError = this.projectValue<string | null>(null);
  private readonly wikiBranches = this.projectValue<readonly string[]>([]);
  /** The branches of the repository, and the saved one also when it is gone. */
  readonly wikiBranchOptions = computed(() => [...new Set([...this.wikiBranches(), ...(this.wikiSourceBranch() ? [this.wikiSourceBranch()] : [])])]
    .sort((a, b) => a.localeCompare(b)));
  readonly projectQuotaWait = this.projectValue<ProjectCliQuotaWaitPolicy | null>(null);
  readonly quotaWaitSaving = this.projectValue(false);
  readonly buildProfileGate = this.projectValue<BuildProfileGateSummary | null>(null);
  constructor() {
    effect(() => {
      const project = this.section() === 'settings/general' ? this.projectName() : null;
      if (project) untracked(() => this.loadWikiBranches(project));
    });
    effect(() => {
      const id = this.projectId();
      const ready = id && this.serverCheckout.statusFor(id)?.state === 'ready';
      if (ready && this.readyCheckoutId !== id) {
        this.readyCheckoutId = id;
        this.reloadBuildProfileGate();
      }
    });
  }
  readonly workspaceId = this.projectValue<string | null>(null);
  readonly workspaceName = this.projectValue<string>('');
  readonly orchestratorSettings = this.projectValue<WorkspaceOrchestratorSettings | null>(null);
  readonly orchModel = computed(() => this.orchestratorSettings()?.orchestratorModel ?? '');
  readonly orchAutonomy = computed(() => this.orchestratorSettings()?.autonomyLevel ?? -1);

  readonly defaultCli = signal<CliType | null>(null);
  readonly defaultModel = signal<string | null>(null);
  readonly defaultThinkingLevel = signal<string | null>(null);

  readonly defaultCapPct = signal<number>(95);
  private readonly caps = signal<Record<string, Record<string, number>>>({});

  readonly capRows = computed<CapSummaryRow[]>(() => {
    const caps = this.caps();
    const out: CapSummaryRow[] = [];
    for (const cli of Object.keys(caps) as CliType[]) {
      const windows = Object.entries(caps[cli] ?? {})
        .filter(([label]) => !!label)
        .map(([windowLabel, capPct]) => ({ windowLabel, capPct }));
      if (windows.length === 0) continue;
      out.push({
        cliType: cli,
        label: cliTypeLabel(cli),
        windows,
      });
    }
    return out;
  });

  ngOnChanges(changes: SimpleChanges): void {
    if (changes['projectName']) {
      this.projectScope.unsubscribe();
      this.projectScope = new Subscription();
      this.readyCheckoutId = null;
      this.reloadBuildProfileGate();
      this.projectScope.add(this.quotaApi.getProjectQuotaWaitPolicy(this.projectName()).subscribe({
        next: policy => this.projectQuotaWait.set(policy),
        error: () => { /* Keep the inherited fallback. */ },
      }));
    } else if (changes['section'] && !changes['section'].firstChange && this.section() === 'settings')
      this.reloadBuildProfileGate();
  }
  ngOnDestroy(): void {
    this.projectScope.unsubscribe();
  }
  ngOnInit(): void {
    // Seed from the status bar cache until the inherited defaults arrive.
    this.defaultCli.set(this.readStoredCli());
    this.defaultModel.set(this.readStoredModel(this.readStoredCli()));
    this.defaultThinkingLevel.set(this.readStoredThinkingLevel(this.readStoredCli()));
    this.clientDefaults.getDefaults().subscribe({
      next: (r) => {
        const cli = r?.defaultCliType;
        if (cli && (CLI_TYPES as string[]).includes(cli)) {
          this.defaultCli.set(cli as CliType);
          this.defaultModel.set(r.defaultModel ?? null);
          this.defaultThinkingLevel.set(r.defaultThinkingLevel ?? null);
        }
      },
      error: () => { /* keep the localStorage-seeded value */ },
    });
    this.quotaApi.getQuotaCaps().subscribe({
      next: (resp) => {
        this.defaultCapPct.set(resp.defaultCapPct);
        this.caps.set(resp.caps ?? {});
      },
      error: () => { /* keep the default-cap fallback */ },
    });
  }

  reloadBuildProfileGate(): void {
    this.loadWorkspaceOrchestratorSettings();
    this.projectScope.add(this.settings.read<{ integrationBranch?: string; pickupMode?: string; executionLocation?: string; testingStrategy?: string; localCodingAdmitted?: boolean }>(this.projectName())
      .subscribe({
        next: project => {
          this.integrationBranch.set(project?.integrationBranch ?? '');
          this.pickupMode.set(project?.pickupMode ?? '');
          this.executionLocation.set(project?.executionLocation ?? '');
          this.localCodingAdmitted.set(project?.localCodingAdmitted ?? null);
          this.testingStrategy.set(project?.testingStrategy ?? '');
        },
        error: () => void 0,
      }));
    if (this.section() === 'settings') this.projectScope.add(this.http.get<{ deployClass?: string }>(`/api/projects/${encodeURIComponent(this.projectName())}/deploy/settings`)
      .subscribe({ next: settings => this.deployClass.set(settings?.deployClass ?? ''), error: () => void 0 }));
    const profileUrl = `/api/projects/${encodeURIComponent(this.projectName())}/build-profile`;
    this.projectScope.add(this.http.get<BuildProfileGateSummary>(profileUrl).subscribe({
      next: summary => this.buildProfileGate.set(summary),
      error: () => { /* Do not infer an empty gate when project discovery failed. */ },
    }));
  }
  private loadWorkspaceOrchestratorSettings(): void {
    // A save can finish before this read identifies the returning project.
    const overlappingSaves = this.pendingWikiSaves();
    this.projectScope.add(this.http.get<WorkspaceListItemLite[]>('/api/v1/workspaces?includeArchived=true')
      .subscribe({
        next: (workspaces) => {
          const name = this.projectName();
          const matches = (project: ProjectSummaryLite) => project.displayName === name || project.id === name;
          const owner = workspaces?.find(workspace => workspace.projects?.some(matches));
          const project = owner?.projects?.find(matches);
          if (!owner || !project) return;
          this.projectId.set(project.id);
          this.repositoryUrl.set(project.repositoryUrl ?? null);
          this.shortCode.set(project.shortCode ?? '');
          const save = overlappingSaves.find(pending => pending.id === project.id);
          this.wikiSourceBranch.set(save?.confirmedBranch ?? project.wikiSourceBranch ?? '');
          this.workspaceId.set(owner.id);
          this.workspaceName.set(owner.displayName);
          this.projectScope.add(this.workspaceOrchestrator.get(owner.id).subscribe({
            next: (s) => this.orchestratorSettings.set(s),
            error: () => { /* card falls back to platform-default labels */ },
          }));
        },
        error: () => { /* no workspace context; card stays hidden */ },
      }));
  }
  private loadWikiBranches(project: string): void {
    this.projectScope.add(this.http.get<{ branches?: { name: string; upstream?: string | null }[] }>(
      `/api/git/inventory?project=${encodeURIComponent(project)}&view=branches`,
    ).subscribe({
      next: inventory => this.wikiBranches.set((inventory.branches ?? []).flatMap(branch => [branch.name, branch.upstream ?? '']).filter(Boolean)),
      error: () => { /* Checkout remains available without branch inventory. */ },
    }));
  }
  setWikiSourceBranch(branch: string): void {
    const id = this.projectId();
    if (!id || this.wikiSourceSaving()) return;
    const name = this.projectName();
    const isCurrent = () => !this.projectScope.closed && this.projectId() === id;
    const save: PendingWikiSave = { id };
    const finish = () => this.pendingWikiSaves.update(saves => saves.filter(pending => pending !== save));
    const selected = branch.trim();
    this.pendingWikiSaves.update(saves => [...saves, save]);
    this.wikiSourceError.set(null);
    this.http.put<{ wikiSourceBranch?: string | null }>(`/api/projects/${encodeURIComponent(id)}`, {
      wikiSourceBranch: selected || undefined,
      clearWikiSourceBranch: selected.length === 0,
    }).pipe(finalize(finish)).subscribe({
      next: project => {
        save.confirmedBranch = project.wikiSourceBranch ?? '';
        if (!isCurrent()) return;
        this.wikiSourceBranch.set(save.confirmedBranch);
        this.notifySaved('Wiki source saved.');
      },
      error: err => {
        const message = err?.error?.error ?? 'Could not update the wiki source.';
        if (isCurrent()) this.wikiSourceError.set(message);
        else this.notifications.error(message, name);
      },
    });
  }
  quotaWaitOverride(): 'inherit' | 'enabled' | 'disabled' {
    const value = this.projectQuotaWait()?.projectEnabled;
    return value === null || value === undefined ? 'inherit' : value ? 'enabled' : 'disabled';
  }

  setProjectQuotaWaitOverride(value: string): void {
    const enabled = value === 'inherit' ? null : value === 'enabled';
    const threshold = value === 'inherit'
      ? null
      : (this.projectQuotaWait()?.projectThresholdMinutes ?? this.projectQuotaWait()?.thresholdMinutes ?? 30);
    this.saveProjectQuotaWait(enabled, threshold);
  }

  setProjectQuotaWaitThreshold(value: number): void {
    const enabled = this.quotaWaitOverride() === 'disabled' ? false : true;
    this.saveProjectQuotaWait(enabled, Math.max(1, Math.min(240, Math.round(Number(value) || 30))));
  }

  private notifySaved(message: string): void {
    const next = this.nextStep();
    this.notifications.success(next ? `${message} Next step: ${next}.` : message);
  }

  private saveProjectQuotaWait(enabled: boolean | null, thresholdMinutes: number | null): void {
    const scope = this.projectScope;
    this.quotaWaitSaving.set(true);
    this.quotaApi.setProjectQuotaWaitPolicy(this.projectName(), enabled, thresholdMinutes).subscribe({
      next: policy => {
        if (scope.closed) return;
        this.projectQuotaWait.set(policy);
        this.quotaWaitSaving.set(false);
        this.notifySaved('Quota reset wait saved.');
      },
      error: () => {
        if (!scope.closed) this.quotaWaitSaving.set(false);
        this.notifications.error('Quota reset wait could not be saved.');
      },
    });
  }

  private readStoredCli(): CliType | null {
    const stored = localStorage.getItem(STORAGE_DEFAULT_CLI);
    return stored && (CLI_TYPES as string[]).includes(stored) ? (stored as CliType) : null;
  }

  private readStoredModel(cli: CliType | null): string | null {
    return cli ? localStorage.getItem(STORAGE_DEFAULT_MODEL_PREFIX + cli) : null;
  }

  private readStoredThinkingLevel(cli: CliType | null): string | null {
    return cli ? localStorage.getItem(STORAGE_DEFAULT_THINKING_PREFIX + cli) : null;
  }

  openWorkspaceSettings(): void {
    this.overlays.open('models');
    this.tabs.open({ kind: 'workspace-settings' });
  }

  openUsageCaps(): void {
    this.overlays.openCliAdmin();
    this.tabs.open({ kind: 'workspace-settings' });
  }
}
