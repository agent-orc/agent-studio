import { ChangeDetectionStrategy, Component, ElementRef, Injector, OnDestroy, OnInit, afterNextRender, computed, effect, inject, input, output, signal, untracked, viewChild } from '@angular/core';
import { TaskService } from '../../../../services/task.service';
import { RemoteHostsService } from '../../services/remote-hosts.service';
import { hydrateApiHost } from '../../services/api-host-disk';
import { ReviewQueueService } from '../../services/review-queue.service';
import { RemoteHostCardComponent } from '../remote-host-card/remote-host-card';
import type { HostActionKind, HostProjectSlots, RemoteHost } from '../../models/remote-host.model';
import type {
  HostProjectPolicyChange,
  RuntimeCapacityChange,
} from '../runtime-capacity-editor/runtime-capacity-editor';
import {
  boardProjectSlotsForHost,
  boardRemoteSlotsForHost,
  deriveBoardRunningTruth,
  latestHostTelemetry,
} from '../../models/running-truth';
import { AddHostWizardComponent } from '../add-host-wizard/add-host-wizard';
import { PurgeRetiredHostsDialogComponent } from '../purge-retired-hosts-dialog/purge-retired-hosts-dialog';
import { type VisibleCliTaskCreated, type VisibleCliTaskWorkspace } from '../../../visible-cli-task';
import { RunnerSetupDialogComponent } from '../runner-setup-dialog/runner-setup-dialog';
import {
  RemoteHostTableState,
  type RemoteHostSortKey,
} from './remote-host-table-state';
import { formatDrainRate, formatReviewDuration } from './auto-review-queue-format';
import {
  groupPhysicalHosts,
  type PhysicalHostGroup,
} from '../../models/physical-host-group';
import { differsFromStableLabel, stableReleaseLabel } from '../../models/host-release-drift';
import { DeploymentCheckpointsComponent } from '../deployment-checkpoints/deployment-checkpoints';
import { ExecutionInfrastructureComponent, oneShotRouteReports } from '../execution-infrastructure/execution-infrastructure';
import { HttpClient } from '@angular/common/http';
import { codingAttachmentTarget } from '../../models/runner-setup.model';
import { AuthSessionState } from '../../../../services/auth.service';
import { EnvironmentMapComponent } from '../environment-map/environment-map';
import { EnvironmentHeaderComponent } from '../environment-header/environment-header';
import { OperationalStallsComponent } from '../operational-stalls/operational-stalls';
import { EnvironmentHostListComponent } from '../environment-host-list/environment-host-list';
import { EnvironmentAttentionComponent } from '../environment-attention/environment-attention';
import { buildEnvironmentAttention } from '../../models/environment-attention';
import { OrchestratorFeedStore } from '../../../orchestrator/state/orchestrator-feed.store';
import { summarizeHostRows } from '../../models/host-summary';
import { OffStableGradesComponent } from '../off-stable-grades/off-stable-grades';
import { ClaimGateHistoryComponent } from '../claim-gate-history/claim-gate-history';
import { CredentialInventoryService } from '../../../credentials/credential-inventory.service';
import { buildEnvironmentMap, type EnvironmentSnapshot } from '../../models/environment-map';

/**
 * Execution Hosts settings page (AGT-1921). The local
 * machine and each remote runner in one sortable table so the whole fleet reads
 * as one picture. Each row carries current operator truth while secondary
 * identity, capability, connection, capacity, and deployment facts are disclosed
 * on demand ({@link RemoteHostCardComponent}).
 *
 */
@Component({
  selector: 'app-remote-hosts-panel',
  standalone: true,
  imports: [
    RemoteHostCardComponent,
    AddHostWizardComponent,
    RunnerSetupDialogComponent,
    PurgeRetiredHostsDialogComponent,
    DeploymentCheckpointsComponent,
    ExecutionInfrastructureComponent,
    EnvironmentMapComponent,
    EnvironmentHeaderComponent,
    OperationalStallsComponent,
    EnvironmentHostListComponent,
    EnvironmentAttentionComponent,
    ClaimGateHistoryComponent,
    OffStableGradesComponent,
  ],
  templateUrl: './remote-hosts-panel.html',
  styleUrl: './remote-hosts-panel.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RemoteHostsPanelComponent implements OnInit, OnDestroy {
  private readonly service = inject(RemoteHostsService);
  private readonly tasks = inject(TaskService);
  private readonly reviewQueue = inject(ReviewQueueService);
  private readonly http = inject(HttpClient);
  private readonly auth = inject(AuthSessionState);
  private readonly credentials = inject(CredentialInventoryService);
  private readonly feed = inject(OrchestratorFeedStore);
  private readonly tableState = new RemoteHostTableState();
  readonly hosts = this.service.hosts;
  private readonly profileDiskRefresh = effect(() => this.refreshApiHost());
  readonly infrastructureReload = signal(0);
  readonly loading = this.service.loading;
  readonly error = this.service.error;
  readonly identityDiagnostics = this.service.identityDiagnostics;
  readonly providerRefusals = this.service.providerRefusals;
  readonly claimGateEvents = this.service.claimGateEvents;
  readonly interactiveUsage = this.service.interactiveUsage;
  readonly wizardOpen = signal(false);
  readonly networked = computed(() => this.auth.status()?.profile === 'networked');
  readonly attachmentHosts = computed(() =>
    this.auth.status()?.standaloneTaskServer && this.auth.status()?.user?.role === 'owner'
      ? this.hosts().filter(host => !!codingAttachmentTarget(host)) : []);
  readonly purgeRetiredOpen = signal(false);
  readonly showRetired = signal(false);
  readonly view = signal<'list' | 'map' | 'installation' | 'history'>('list');
  private readonly injector = inject(Injector);
  private readonly hostList = viewChild(EnvironmentHostListComponent);
  private readonly backButton = viewChild<ElementRef<HTMLButtonElement>>('backButton');
  readonly detailOpen = signal(false);
  readonly selectedId = signal<string | null>(null);
  readonly environment = signal<EnvironmentSnapshot | null>(null);
  readonly environmentMap = computed(() => buildEnvironmentMap(
    this.hostGroups(), this.environment(), host => this.boardSlots(host), this.credentials.inventory()));
  readonly setupHost = signal<RemoteHost | null>(null);
  readonly pendingConfirmation = signal<{ kind: 'retire' | 'delete'; host: RemoteHost } | null>(null);
  readonly confirmationTitle = computed(() => {
    const pending = this.pendingConfirmation();
    if (!pending) return '';
    return pending.kind === 'retire' ? `Retire ${pending.host.name}?` : `Delete ${pending.host.name} permanently?`;
  });
  readonly confirmationText = computed(() => {
    const pending = this.pendingConfirmation();
    if (!pending) return '';
    if (pending.kind === 'delete') return 'This removes the already-retired identity file and cannot be undone. Historical task attribution may retain the old client id as plain text.';
    const active = pending.host.activeTaskCount ?? 0;
    const work = active > 0 ? `The ${active} running task(s) will finish first; then the client retires.` : 'With no running work, the client retires immediately.';
    return `No new leases will be granted. ${work} It remains visible and can be revived.`;
  });
  readonly workspaces = input<readonly VisibleCliTaskWorkspace[]>([]);
  readonly openTask = output<VisibleCliTaskCreated>();
  /** Ticking clock so relative heartbeat labels stay fresh without per-card timers. */
  readonly now = signal<number>(Date.now());
  private tickHandle: ReturnType<typeof setInterval> | null = null;
  private usageHandle: ReturnType<typeof setInterval> | null = null;
  /** Header tallies reconcile to visible physical machines and role sub-rows. */
  readonly hostGroups = computed(() => groupPhysicalHosts(this.hosts(), this.showRetired()));
  private handledHostLink = '';
  /** The hash as a signal, so a host link from the footer also works while this page is open. */
  private readonly hash = signal(window.location.hash);
  private readonly onHashChange = () => this.hash.set(window.location.hash);
  private readonly loadHistory = effect(() => {
    if (this.view() === 'history') untracked(() => this.service.loadClaimGateEvents());
  });
  readonly linkedHostId = signal<string | null>(null);
  readonly linkedSection = signal<'load' | 'connection' | 'capabilities' | null>(null);
  /** AGT-3840: the held capability a pickup hold or a held review linked to. */
  readonly linkedCapability = signal<string | null>(null);
  private readonly hostLink = effect(() => {
    const groups = this.hostGroups();
    const params = new URLSearchParams(this.hash().split('?')[1] ?? '');
    const raw = params.get('host');
    const capability = params.get('capability');
    const linkKey = capability ? `${raw}|${capability}` : raw;
    if (!raw || linkKey === this.handledHostLink || !groups.length) return;
    const id = raw.replace(/^machine:/, '');
    const group = groups.find(item => item.id === id
      || item.roles.some(role => role.id === id || role.clientId === id));
    if (!group) return;
    this.handledHostLink = linkKey!;
    // A capability belongs to one role, so the link opens that role's row.
    const role = capability ? group.roles.find(item => item.id === id || item.clientId === id) : undefined;
    const target = role?.id ?? group.id;
    this.linkedHostId.set(target);
    this.linkedCapability.set(capability);
    this.linkedSection.set(capability ? 'capabilities'
      : params.get('view') === 'telemetry' ? 'load' : params.has('link') ? 'connection' : null);
    this.view.set('list');
    this.selectHost(target);
    this.setExpanded(target, true);
  });

  /** Hosts whose runner reported its one shot claim route unavailable, oldest first. */
  readonly oneShotRouteReports = computed(() => oneShotRouteReports(this.hosts()));
  readonly retiredCount = computed(() => this.hosts().filter(host => host.status === 'retired').length);
  readonly total = computed(() => this.hostGroups().length);
  readonly gateWorkers = computed(() => this.environment()?.gateWorkers ?? []);
  readonly summary = computed(() => summarizeHostRows(this.hostGroups(), this.gateWorkers(), this.now()));
  readonly machineCount = computed(() => this.summary().machines);
  readonly attention = computed(() => buildEnvironmentAttention({ hosts: this.hosts(),
    stalls: this.feed.openStalls(), identities: this.identityDiagnostics(),
    failures: this.service.runnerInfrastructureFailures(), review: this.reviewQueueSnapshot(), now: this.now() }));
  readonly orderedGroups = computed(() => [...this.hostGroups()].sort((a, b) =>
    Number(this.groupNeedsAttention(b)) - Number(this.groupNeedsAttention(a)) || a.name.localeCompare(b.name)));
  readonly selectedGroup = computed(() => this.hostGroups().find(group => group.id === this.currentSelection()) ?? null);
  readonly selectedHost = computed(() => this.hostGroups().flatMap(group => group.roles)
    .find(host => host.id === this.currentSelection()) ?? this.selectedGroup()?.machine ?? null);
  readonly selectedGate = computed(() => this.gateWorkers().find(gate => `gate:${gate.id}` === this.currentSelection()) ?? null);
  readonly selectedRepositoryAccess = computed(() => {
    const selected = this.currentSelection();
    const id = this.selectedGroup()?.roles[0]?.id ?? selected;
    return this.environmentMap().machines.flatMap(machine => machine.nodes)
      .find(node => node.hostId === id)?.repositoryAccess ?? 'unknown';
  });
  readonly currentSelection = computed(() => {
    if (this.selectedId()) return this.selectedId();
    const firstIssueHost = this.attention().find(cause => cause.hostId)?.hostId;
    const issueGroup = this.orderedGroups().find(group => group.roles.some(role => role.id === firstIssueHost));
    return issueGroup?.id ?? this.orderedGroups()[0]?.id
      ?? (this.gateWorkers()[0] ? `gate:${this.gateWorkers()[0].id}` : null);
  });
  readonly boardRunningTruth = computed(() =>
    deriveBoardRunningTruth(this.tasks.grouped().progress));
  readonly readyCandidateTasks = computed(() => this.tasks.grouped().ready
    .filter(task => (task.betterCandidates?.candidates.length ?? 0) > 0));
  readonly sortKey = this.tableState.sortKey;
  readonly sortDirection = this.tableState.direction;
  readonly sortedHostGroups = computed(() =>
    this.tableState.sort(this.hostGroups(), host => this.boardSlots(host)));
  readonly linkFailures = computed(() => this.hosts().filter(host =>
    !!host.runnerLink?.notificationRaisedAt && host.runnerLink.state !== 'up'));
  /** Release reference and drift tally for the header (AGT-2826). */
  readonly stableRelease = this.service.stableRelease;
  readonly stableReleaseLabel = computed(() => stableReleaseLabel(this.stableRelease()));
  readonly behindReleaseCount = computed(() => this.hostGroups()
    .filter(group => group.machine.releaseDrift?.state === 'behind').length);
  /** "1 differs from Stable 3d61e8b": same version, another commit (AGT-3689). */
  readonly differsReleaseLabel = computed(() => {
    const count = this.hostGroups().filter(group => group.machine.releaseDrift?.state === 'differs').length;
    if (!count) return null;
    const label = differsFromStableLabel(this.stableRelease());
    return count === 1 ? `1 ${label}` : `${count} ${label.replace(/^differs/, 'differ')}`;
  });

  /** Auto-review post-processing queue snapshot (AGT-2645). */
  readonly reviewQueueSnapshot = computed(() => this.reviewQueue.snapshot());
  readonly reviewDrainRateLabel = computed(() => {
    const snapshot = this.reviewQueueSnapshot();
    return snapshot ? formatDrainRate(snapshot.drainRatePerMinute) : '-';
  });
  readonly reviewDurationLabel = computed(() => {
    const snapshot = this.reviewQueueSnapshot();
    return snapshot ? formatReviewDuration(snapshot.medianReviewDurationMs) : '-';
  });
  ngOnInit(): void {
    this.tableState.hydrate();
    try {
      const stored = localStorage.getItem(this.viewStorageKey());
      this.view.set(stored === 'map' || stored === 'installation' || stored === 'history' ? stored : 'list');
    }
    catch { this.view.set('list'); }
    this.service.ensureLoaded();
    this.credentials.ensureLoaded();
    this.loadEnvironment();
    this.service.refreshInteractiveUsage();
    this.reviewQueue.refresh();
    this.tickHandle = setInterval(() => {
      this.now.set(Date.now());
      this.refreshApiHost();
      if (this.auth.status()?.standaloneTaskServer) this.service.refresh();
    }, 30_000);
    window.addEventListener('hashchange', this.onHashChange);
    this.usageHandle = setInterval(() => this.service.refreshInteractiveUsage(), 5_000);
  }

  ngOnDestroy(): void {
    window.removeEventListener('hashchange', this.onHashChange);
    if (this.tickHandle) clearInterval(this.tickHandle);
    if (this.usageHandle) clearInterval(this.usageHandle);
  }
  reload(): void {
    this.service.reload();
    this.refreshApiHost();
    if (this.view() === 'history') this.service.loadClaimGateEvents();
    this.infrastructureReload.update(value => value + 1);
    this.loadEnvironment();
    this.credentials.load();
  }
  private refreshApiHost(): void {
    const profile = this.auth.status()?.profile;
    if (profile) hydrateApiHost(this.http, this.hosts, profile !== 'networked');
  }
  private loadEnvironment(): void {
    this.http.get<EnvironmentSnapshot>('/api/v1/management/environment').subscribe({
      next: snapshot => this.environment.set(snapshot),
      error: () => this.environment.set(null),
    });
  }
  private viewStorageKey(): string {
    return `atp.environment.view.v1.${this.auth.status()?.user?.id ?? 'local'}`;
  }
  setView(view: 'list' | 'map' | 'installation' | 'history'): void {
    this.view.set(view);
    try { localStorage.setItem(this.viewStorageKey(), view); }
    catch { return; }
  }
  selectMapHost(id: string): void {
    const group = this.hostGroups().find(item => item.roles.some(role => role.id === id));
    const gate = this.gateWorkers().find(worker => worker.id === id);
    this.setView('list');
    this.selectHost(group?.id ?? (gate ? `gate:${gate.id}` : id));
  }
  reconnect(id: string): void { this.service.reconnect(id); }
  selectHost(id: string): void {
    this.selectedId.set(id);
    this.detailOpen.set(true);
    // The container query exposes Back only when the detail replaces the list.
    afterNextRender(() => this.backButton()?.nativeElement.focus(), { injector: this.injector });
  }
  backToList(): void {
    this.detailOpen.set(false);
    afterNextRender(() => this.hostList()?.focusRow(this.selectedId()), { injector: this.injector });
  }
  onDetailKeydown(event: KeyboardEvent): void {
    if ((event.target as HTMLElement).closest('input, textarea, select, [contenteditable="true"]')) return;
    const owner = event.currentTarget as HTMLElement;
    const step = 38;
    let target: number;
    switch (event.key) {
      case 'ArrowDown': target = owner.scrollTop + step; break;
      case 'ArrowUp': target = owner.scrollTop - step; break;
      case 'PageDown': target = owner.scrollTop + owner.clientHeight; break;
      case 'PageUp': target = owner.scrollTop - owner.clientHeight; break;
      case 'Home': target = 0; break;
      case 'End': target = owner.scrollHeight; break;
      default: return;
    }
    event.preventDefault(); event.stopPropagation(); owner.scrollTop = target;
  }
  groupNeedsAttention(group: PhysicalHostGroup): boolean {
    return group.roles.some(role => role.status === 'degraded' || role.status === 'offline'
      || role.taskServerConnection?.status === 'unreachable' || role.runnerLink?.state === 'down'
      || role.claimLoadGate?.state === 'closed' || !!role.codingPause);
  }
  /** List rows read the daemon's slot telemetry, the count the detail pane shows; board leases fill in without a sample. */
  slotFn = (host: RemoteHost): number => latestHostTelemetry(host)?.activeSlots ?? this.boardSlots(host);
  selectedRoles(): readonly RemoteHost[] {
    const group = this.selectedGroup();
    const host = this.selectedHost();
    return group ? group.roles : host ? [host] : [];
  }
  selectedSlots(): number { return this.selectedRoles().reduce((sum, role) => sum + this.boardSlots(role), 0); }
  linkFailureMessage(host: RemoteHost): string { return host.runnerLink?.lastError ?? 'The runner heartbeat is late and recovery is active.'; }

  boardSlots(host: RemoteHost): number {
    const truth = this.boardRunningTruth();
    return host.role === 'local' ? truth.local : boardRemoteSlotsForHost(truth, host);
  }

  /** Per-project consumption of one host's shared slot ceiling. */
  projectSlots(host: RemoteHost): readonly HostProjectSlots[] {
    return host.role === 'local'
      ? []
      : boardProjectSlotsForHost(this.boardRunningTruth(), host);
  }

  sort(key: RemoteHostSortKey): void {
    this.tableState.selectSort(key);
  }
  ariaSort(key: RemoteHostSortKey): 'ascending' | 'descending' | 'none' {
    if (this.sortKey() !== key) return 'none';
    return this.sortDirection() === 'asc' ? 'ascending' : 'descending';
  }

  sortIndicator(key: RemoteHostSortKey): string {
    if (this.sortKey() !== key) return '';
    return this.sortDirection() === 'asc' ? '↑' : '↓';
  }

  isExpanded(hostId: string): boolean {
    return this.tableState.isExpanded(hostId);
  }

  setExpanded(hostId: string, expanded: boolean): void {
    this.tableState.setExpanded(hostId, expanded);
  }

  toggleRetired(): void {
    this.showRetired.update(value => !value);
    if (this.selectedId() && !this.hostGroups().some(group =>
      group.id === this.selectedId() || group.roles.some(role => role.id === this.selectedId()))) {
      this.selectedId.set(null);
      this.detailOpen.set(false);
    }
  }

  roleSlots(group: PhysicalHostGroup): Readonly<Record<string, number>> { return Object.fromEntries(group.roles.map(role => [role.id, this.boardSlots(role)])); }

  groupSlots(group: PhysicalHostGroup): number { return group.roles.reduce((total, role) => total + this.boardSlots(role), 0); }

  openWizard(): void { this.wizardOpen.set(true); }
  closeWizard(): void { this.wizardOpen.set(false); }
  openPurgeRetired(): void { this.purgeRetiredOpen.set(true); }
  closePurgeRetired(): void { this.purgeRetiredOpen.set(false); }
  openSetup(host: RemoteHost): void { this.setupHost.set(host); }
  closeSetup(): void { this.setupHost.set(null); }

  onSetupTaskCreated(task: VisibleCliTaskCreated): void {
    this.setupHost.set(null);
    this.openTask.emit(task);
  }

  runHostEnrolled(): void {
    this.wizardOpen.set(false);
    this.service.reload();
  }

  onCapacityChange(change: RuntimeCapacityChange): void {
    this.service.setCapacity(
      change.id,
      change.maxParallelism,
      change.targetLoadPercent,
      change.rampStrategy,
    );
  }

  onProjectPolicyChange(change: HostProjectPolicyChange): void {
    this.service.setProjectPolicy(
      change.id,
      change.allowAllProjects,
      change.allowedProjectIds,
      change.expectedVersion,
    );
  }

  onAction(evt: { kind: HostActionKind; id: string }): void {
    const host = this.hosts().find(item => item.id === evt.id);
    if (!host) return;
    if (evt.kind === 'retire' || evt.kind === 'delete') {
      this.pendingConfirmation.set({ kind: evt.kind, host });
      return;
    }
    switch (evt.kind) {
      case 'reprobe': this.service.reprobe(evt.id); break;
      case 'reconnect': this.service.reconnect(evt.id); break;
      case 'pause-link': this.service.pauseLink(evt.id); break;
      case 'resume-link': this.service.resumeLink(evt.id); break;
      case 'drain': this.service.drain(evt.id); break;
      case 'resume': this.service.resume(evt.id); break;
      case 'update-clis': this.service.updateClis(evt.id); break;
      case 'cancel-cli-update': this.service.cancelCliUpdate(evt.id); break;
      case 'revive': this.service.revive(evt.id); break;
    }
  }

  onCapabilityReprobe(evt: { id: string; capability: string }): void {
    this.service.reprobeCapability(evt.id, evt.capability);
  }

  cancelConfirmation(): void { this.pendingConfirmation.set(null); }

  confirmLifecycleAction(): void {
    const pending = this.pendingConfirmation();
    if (!pending) return;
    this.pendingConfirmation.set(null);
    if (pending.kind === 'retire') this.service.retire(pending.host.id);
    else this.service.permanentlyDelete(pending.host.id);
  }
}
