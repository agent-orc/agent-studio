import { HostNameEditorComponent } from '../../../../components/host-name-editor/host-name-editor.component';
import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { cliTypeIcon, cliTypeLabel } from '../../../../services/format.util';
import type { CliType } from '../../../../models/task.model';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { CapabilityHealthComponent } from '../capability-health/capability-health';
import { GitTokenCapabilityComponent } from '../git-token-capability/git-token-capability';
import { HostWorkloadSummaryComponent } from '../host-workload-summary/host-workload-summary';
import { hostSandboxChecks, HostSandboxChecksComponent } from '../host-sandbox-checks/host-sandbox-checks';
import { HostTelemetryHistoryComponent } from '../host-telemetry-history/host-telemetry-history';
import { HostFilesystemListComponent } from '../host-filesystem-list/host-filesystem-list';
import { HostReleaseIdentityComponent } from '../host-release-identity/host-release-identity';
import { CodingReadinessComponent } from '../coding-readiness/coding-readiness';
import { RemoteHostDetailSummaryComponent } from '../remote-host-detail-summary/remote-host-detail-summary';
import { HostCredentialsComponent } from '../host-credentials/host-credentials';
import { ReviewRestartHistoryComponent } from '../review-restart-history/review-restart-history';
import { ReviewHostUpdateComponent } from '../review-host-update/review-host-update';
import { capabilityReady } from '../../models/host-readiness';
import { roleSlotTotal } from '../../models/role-slots';
import type { DetailSection, HostDetailLink } from '../../models/host-detail-link';
import {
  RuntimeCapacityEditorComponent,
  type HostProjectPolicyChange,
  type RuntimeCapacityChange,
} from '../runtime-capacity-editor/runtime-capacity-editor';
import {
  clampPct,
  diskUsedPct,
  formatDisk,
  formatMemory,
  hostRoleLabel,
  hostIsStale,
  hostStatusLabel,
  hostStatusIndicatorTone,
  hostStatusTone,
  meterTone,
  ramUsedPct,
  relativeHeartbeat,
  taskServerRouteStatus,
  type HostActionKind,
  type HostProjectSlots,
  type MeterTone,
  type RemoteHost,
  type RemoteChatUsage,
} from '../../models/remote-host.model';
import { freshHostTelemetry, latestHostTelemetry } from '../../models/running-truth';
import { HostCodingPauseComponent } from '../host-coding-pause/host-coding-pause';
import { claimLoadGateDetail, claimLoadGateLabel } from '../../models/claim-load-gate';
import { reviewImageComparison, shortImageDigest, type ReviewImageComparison, type StableReleaseIdentity } from '../../models/host-release-drift';
import { reviewUpdateTarget } from '../../models/review-host-update';
import {
  claudeSignInTarget,
  providerAuthBadgesForHost,
  providerAuthTone,
  providerLoginStateLabel,
  providerSignInLabel,
  signInTarget,
  type ProviderAuthBadge,
} from '../../models/provider-auth.model';
import { CodexSignInDialogService } from '../../services/codex-sign-in-dialog.service';
import { ClaudeSignInDialogService } from '../../services/claude-sign-in-dialog.service';
import { HostCredentialBadgeComponent } from '../../../credentials/host-credential-badge/host-credential-badge.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { hostReadiness, hostReadinessTone } from '../../models/host-readiness';
import { IconComponent } from '../../../../components/icon/icon.component';
/** One meter row (RAM / CPU / Disk) resolved for the template. */
interface Meter {
  key: string;
  label: string;
  detail: string;
  pct: number;
  tone: MeterTone;
}
/**
 * One execution location in the Remote-Hosts table (AGT-1921 / AGT-2629): one
 * compact row with detail. The parent preserves disclosure across sorting.
 *
 * Status is encoded with the shared status indicator, and acute states (degraded / offline)
 * additionally wash the affected row with a warn / error tint, never a left
 * accent bar (style-guide R1). History (retired / draining) renders calm (R4).
 */
@Component({
  selector: 'app-remote-host-card',
  standalone: true,
  imports: [
    IconComponent,
    HostCodingPauseComponent,
    HostNameEditorComponent,
    DatePipe,
    AppTooltipDirective,
    CapabilityHealthComponent,
    GitTokenCapabilityComponent,
    HostWorkloadSummaryComponent,
    HostTelemetryHistoryComponent,
    HostSandboxChecksComponent,
    HostFilesystemListComponent,
    HostReleaseIdentityComponent,
    RuntimeCapacityEditorComponent,
    RemoteHostDetailSummaryComponent,
    CodingReadinessComponent,
    HostCredentialsComponent,
    HostCredentialBadgeComponent,
    StatusIndicatorComponent,
    ReviewRestartHistoryComponent,
    ReviewHostUpdateComponent,
  ],
  templateUrl: './remote-host-card.html',
  styleUrl: './remote-host-card.scss',
  host: {
    'data-testid': 'remote-host-card',
    '[attr.data-tone]': 'tone()',
    '[attr.data-host]': 'host().id',
    '[attr.data-retired]': 'retired()',
  },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RemoteHostCardComponent {
  readonly readinessTone = hostReadinessTone;
  readonly providerLoginStateLabel = providerLoginStateLabel;
  readonly providerAuthTone = providerAuthTone;
  private readonly codexSignIn = inject(CodexSignInDialogService);
  private readonly claudeSignIn = inject(ClaudeSignInDialogService);
  readonly host = input.required<RemoteHost>();
  readonly readiness = computed(() => hostReadiness(this.host(), this.now()));
  readonly repositoryAccess = input('Unknown');
  readonly roles = input<readonly RemoteHost[]>([]);
  /** AGT-3690: restarts are recorded per role identity, so the machine reads all of them. */
  readonly restartHosts = computed(() => [this.host(), ...this.roles()]);
  /** The newest restart of any role; the machine row otherwise shows only its coding role's. */
  readonly latestRestart = computed(() => this.restartHosts()
    .filter(role => !!role.restartedAt)
    .sort((left, right) => Date.parse(right.restartedAt ?? '') - Date.parse(left.restartedAt ?? ''))[0] ?? null);
  readonly rolesShareRelease = computed(() => {
    const roles = this.roles();
    const key = (role: RemoteHost) => role.release?.releaseId ?? role.releaseId ?? role.release?.version ?? null;
    return roles.length <= 1 || roles.every(role => key(role) === key(roles[0]));
  });
  /**
   * The review role's running image next to the image the server expects for
   * this host (AGT-3689). Null for a machine without a review image report.
   */
  readonly reviewImage = computed(() => {
    const host = this.host();
    const role = this.roles().find(candidate => candidate.serviceRole === 'review')
      ?? (host.serviceRole === 'review' ? host : null);
    return role ? reviewImageComparison(role.release, role.releaseDrift) : null;
  });
  readonly reviewUpdate = computed(() => reviewUpdateTarget(
    this.host().serviceRole === 'review' ? [this.host()] : this.roles(), this.stableRelease()));
  readonly shortImageDigest = shortImageDigest;
  reviewImageTone(image: ReviewImageComparison): StatusTone {
    return image.state === 'matches' ? 'success' : image.state === 'differs' ? 'warning' : 'neutral';
  }
  reviewImageLabel(image: ReviewImageComparison): string {
    return image.state === 'matches' ? 'Matches expected'
      : image.state === 'differs' ? 'Differs from expected'
        : image.state === 'unpinned' ? 'No expected image on this server' : 'Running image not reported';
  }
  /** Board-local process runs or remote leased runs attributed to this host. */
  readonly boardActiveSlots = input(0);
  /**
   * Which projects hold this host's slots. Supplied by the panel from the same
   * board lease truth as {@link boardActiveSlots}, so the per-project rows and
   * the active-slot total always reconcile.
   */
  readonly projectSlots = input<readonly HostProjectSlots[]>([]);
  readonly allChatUsage = input<readonly RemoteChatUsage[]>([]);
  readonly chatUsage = computed(() => {
    const host = this.host();
    const names = new Set([host.name, host.id, host.clientId].map(name => name.toLowerCase()));
    return this.allChatUsage().filter(row => names.has(row.hostName.toLowerCase()));
  });
  readonly expanded = input(false);
  /** The section, and for a held key the capability, a link opened this host for. */
  readonly link = input<HostDetailLink | null>(null);
  /** The release every row is measured against; null until it is loaded. */
  readonly stableRelease = input<StableReleaseIdentity | null>(null);
  /** Injected clock so the relative heartbeat label ticks without a per-card timer. */
  readonly now = input<number>(Date.now());
  readonly action = output<{ kind: HostActionKind; id: string }>();
  /** AGT-3840: re-probe one held capability of this role. */
  readonly capabilityReprobe = output<{ id: string; capability: string }>();
  readonly capacityChange = output<RuntimeCapacityChange>();
  readonly postMergeSetting = computed(() => {
    const capability = this.host().capabilityHealth?.find(item => item.key === 'coding:post-merge');
    if (!capability) return 'Unknown';
    return capability.advertisedStatus === 'ready' ? 'Enabled' : 'Excluded';
  });
  readonly projectPolicyChange = output<HostProjectPolicyChange>();
  readonly setup = output<RemoteHost>();
  readonly expandedSections = signal<readonly DetailSection[]>([]);
  private readonly element = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);
  private openedLink: HostDetailLink | null = null;
  /** Opens a link's section once and scrolls to it; a later return to the host leaves the pane alone. */
  private readonly openLinkedSection = effect(() => {
    const link = this.link(), section = link?.section;
    if (!section || link === this.openedLink) return;
    this.openedLink = link;
    if (!untracked(() => this.isSectionExpanded(section))) this.toggleSection(section);
    // The write phase runs before a linked capability row takes the scroll position and the focus.
    afterNextRender({ write: () => {
      const target = this.element.nativeElement.querySelector(`[data-testid="remote-host-detail-section-${section}"]`);
      target?.scrollIntoView?.({ block: 'start' });
      target?.querySelector('button')?.focus({ preventScroll: true });
    } }, { injector: this.injector });
  });
  readonly relativeHeartbeat = relativeHeartbeat;
  readonly liveLoading = computed(() => this.host().liveDataState === 'loading');
  readonly liveError = computed(() => this.host().liveDataState === 'error');
  readonly tone = computed(() => this.liveLoading() ? 'idle' : hostStatusTone(this.host().status));
  readonly indicatorTone = computed<StatusTone>(() => this.liveLoading() ? 'running' : hostStatusIndicatorTone(this.host().status));
  readonly statusLabel = computed(() => this.liveLoading() ? 'Loading live status' : hostStatusLabel(this.host().status));
  readonly statusReason = computed(() => this.host().diskPressureReason ?? (this.host().status === 'degraded'
    ? 'A runner role is degraded. Inspect its role row and Capabilities detail.' : null));
  readonly filesystems = computed(() => this.host().filesystems
    ?? this.host().telemetry?.points.at(-1)?.filesystems ?? []);
  readonly roleLabel = computed(() => hostRoleLabel(this.host().role));
  readonly heartbeatLabel = computed(() => this.liveLoading()
    ? 'loading…'
    : relativeHeartbeat(this.host().lastHeartbeatAt, this.now()));
  readonly linkLabel = computed(() => {
    const link = this.host().runnerLink;
    if (!link) return this.host().role === 'local' ? 'Local' : 'Not configured';
    const age = Math.max(0, this.now() - Date.parse(link.since));
    const ageLabel = age < 60_000 ? `${Math.floor(age / 1000)}s`
      : age < 3_600_000 ? `${Math.floor(age / 60_000)}m` : `${Math.floor(age / 3_600_000)}h`;
    return `${link.state[0].toUpperCase()}${link.state.slice(1)} · ${ageLabel} ago`;
  });
  readonly linkIndicatorTone = computed<StatusTone>(() => {
    const state = this.host().runnerLink?.state;
    return state === 'up' ? 'success' : state === 'paused' || !state ? 'neutral' : 'warning';
  });
  readonly linkTooltip = computed(() => {
    const link = this.host().runnerLink;
    if (!link) return this.host().role === 'local' ? 'Local process; no runner link needed.'
      : 'No runner link reported. Expand Connection and select Set up agent host.';
    return `${link.state} since ${link.since}. ${link.lastError ?? 'No error reported.'}`;
  });
  readonly retired = computed(() => this.host().status === 'retired');
  readonly stale = computed(() => !this.liveLoading() && hostIsStale(this.host().lastHeartbeatAt, this.now()));
  readonly latestTelemetry = computed(() => latestHostTelemetry(this.host()));
  readonly liveTelemetry = computed(() => freshHostTelemetry(this.host(), this.now()));
  readonly telemetryStale = computed(() =>
    this.latestTelemetry() !== null && this.liveTelemetry() === null);
  readonly taskServerRouteLabel = computed(() => {
    switch (taskServerRouteStatus(this.host())) {
      case 'reachable': return 'reachable';
      case 'degraded': return 'degraded';
      case 'unreachable': return 'unreachable';
      case 'unknown': return 'not reported';
    }
  });

  readonly meters = computed<Meter[]>(() => {
    const h = this.host();
    const s = h.stats;
    if (!s || this.stale()) return [];
    const ram = ramUsedPct(s) ?? 0;
    const disk = diskUsedPct(s) ?? 0;
    const load = Math.round(clampPct(s.cpuLoadPct));
    return [
      {
        key: 'ram',
        label: 'RAM',
        detail: `${formatMemory(s.ramTotalMb - s.ramFreeMb)} / ${formatMemory(s.ramTotalMb)}`,
        pct: ram,
        tone: meterTone(ram),
      },
      {
        key: 'cpu',
        label: 'CPU',
        detail: `${s.cpuCores} cores · ${s.cpuModel}`,
        pct: load,
        tone: meterTone(load),
      },
      ...(s.diskTotalGb > 0 ? [{
        key: 'disk',
        label: 'Disk',
        detail: `${formatDisk(s.diskTotalGb - s.diskFreeGb)} / ${formatDisk(s.diskTotalGb)}`,
        pct: disk,
        tone: meterTone(disk),
      } as Meter] : []),
    ];
  });

  readonly taskInflowLabel = computed(() => {
    const host = this.host();
    if (this.liveLoading()) return 'loading…';
    if (this.liveError()) return 'unknown';
    if (this.retired()) return 'retired';
    if (host.status === 'draining') return 'blocked';
    return this.stale() ? 'unknown' : 'open';
  });
  readonly daemonLabel = computed(() => {
    if (this.liveLoading()) return 'loading live status…';
    if (this.liveError()) return 'status unavailable';
    return this.stale() ? 'stopped' : (this.host().daemonState ?? 'running');
  });
  /**
   * Occupied slots as the role daemons report them, summed over the machine's
   * roles. "Slots", "Capacity" and "Host work" all read this one count; board
   * leases are the comparison source, not a second slot number.
   */
  readonly telemetrySlots = computed(() => {
    const roles = this.roles().length ? this.roles() : [this.host()];
    const sampled = roles.filter(role => latestHostTelemetry(role) !== null);
    if (!sampled.length) return null;
    return {
      active: sampled.reduce((total, role) => total + (latestHostTelemetry(role)?.activeSlots ?? 0), 0),
      stale: sampled.some(role => freshHostTelemetry(role, this.now()) === null),
    };
  });
  readonly runSlotsLabel = computed(() => {
    if (this.liveLoading()) return 'Loading daemon telemetry…';
    if (this.liveError()) return 'Live count unavailable';
    const slots = this.telemetrySlots();
    if (!slots) return 'No slot telemetry';
    return slots.stale ? `${slots.active} active · stale` : `${slots.active} active`;
  });
  readonly runSlotsDiverge = computed(() => {
    const slots = this.telemetrySlots();
    return slots !== null && !slots.stale && slots.active !== this.boardActiveSlots();
  });
  readonly runSlotsTooltip = computed(() => {
    const slots = this.telemetrySlots();
    if (!slots || slots.stale) return 'Active-slot telemetry is stale or unavailable.';
    if (this.runSlotsDiverge()) {
      const boardSource = this.host().role === 'remote' ? 'live remote leases' : 'live local executions';
      return `Sources disagree: telemetry reports ${slots.active} active slots; the board reports ${this.boardActiveSlots()} ${boardSource} for this host.`;
    }
    return `Telemetry and board leases agree on ${slots.active} active ${slots.active === 1 ? 'slot' : 'slots'}.`;
  });
  readonly failedProjectPreflights = computed(() =>
    (this.host().projectPreflights ?? []).filter(preflight => preflight.status === 'failed'),
  );
  readonly providerAuthBadges = computed(() => providerAuthBadgesForHost(this.host(), this.now()));
  readonly slotTotal = computed(() => roleSlotTotal(this.host()));
  readonly roleSlotCapacity = computed(() => {
    const totals = this.roles().map(roleSlotTotal).filter((value): value is number => value !== null);
    return totals.length === this.roles().length
      ? totals.reduce((total, value) => total + value, 0)
      : null;
  });
  /** The "Slots" fact: telemetry active over role capacity, marked stale like Host work. */
  readonly machineSlotsLabel = computed(() => {
    const slots = this.telemetrySlots();
    const capacity = `${this.roleSlotCapacity() ?? 'Unknown'}`;
    if (!slots) return `Unknown / ${capacity}`;
    return `${slots.active} / ${capacity}${slots.stale ? ' · stale' : ''}`;
  });
  readonly loadPct = computed(() => {
    if (this.liveLoading() || this.liveError() || this.stale()) return null;
    const load = this.host().stats?.cpuLoadPct;
    return load === null || load === undefined ? null : Math.round(clampPct(load));
  });
  readonly loadLabel = computed(() => this.loadPct() === null ? null : `${this.loadPct()}%`);
  readonly detailId = computed(() => `remote-host-detail-${this.host().id.replace(/[^a-zA-Z0-9_-]/g, '-')}`);
  readonly sandboxChecks = computed(() => hostSandboxChecks(this.roles().length ? this.roles() : [this.host()]));
  readonly unavailableAuthCount = computed(() =>
    this.providerAuthBadges().filter(auth => auth.state === 'unavailable').length);
  readonly cliDriftCount = computed(() => this.host().installedClis?.filter(cli => cli.isBelowTarget).length ?? 0);
  readonly cliUpdateActive = computed(() => ['draining', 'ready', 'upgrading', 'probing']
    .includes(this.host().cliUpdate?.state ?? ''));
  readonly cliUpdateTone = computed<StatusTone>(() => this.cliUpdateActive() ? 'running'
    : this.host().cliUpdate?.state === 'failed' ? 'danger' : 'neutral');
  readonly cliUpdateLabel = computed(() => {
    const update = this.host().cliUpdate;
    if (!update) return null;
    const elapsed = Math.max(0, this.now() - Date.parse(update.requestedAt));
    const elapsedLabel = elapsed < 60_000 ? `${Math.floor(elapsed / 1000)}s`
      : elapsed < 3_600_000 ? `${Math.floor(elapsed / 60_000)}m` : `${Math.floor(elapsed / 3_600_000)}h`;
    if (update.state === 'draining') return `Draining · ${update.activeSlots} active · ${elapsedLabel} elapsed`;
    if (update.state === 'ready') return 'Drained · waiting for the host updater';
    return `${update.state} · ${elapsedLabel} elapsed`;
  });
  readonly identitySummary = computed(() => {
    const count = this.roles().length || 1;
    return `${count} ${count === 1 ? 'role' : 'roles'} · ${this.host().os}`;
  });
  readonly connectionSummary = computed(() =>
    `${this.daemonLabel()} · Task Server ${this.taskServerRouteLabel()} · ${this.heartbeatLabel()}`);
  readonly capabilitySummary = computed(() => {
    const host = this.host();
    const ok = host.capabilityHealth?.length ? host.capabilityHealth.filter(capabilityReady).length : host.capabilities.length;
    const items = this.sandboxChecks().filter(check => !check.ready).map(check => check.label);
    items.push(`${ok} ${ok === 1 ? 'capability' : 'capabilities'} ok`);
    if (this.cliDriftCount()) items.push(`${this.cliDriftCount()} CLI update due`);
    if (this.unavailableAuthCount()) items.push(`${this.unavailableAuthCount()} auth unavailable`);
    return items.join(' · ');
  });
  readonly capacitySummary = computed(() => {
    const total = this.roleSlotCapacity();
    const active = this.telemetrySlots()?.active ?? 'Unknown';
    const slots = total === null ? `${active} active · capacity not reported` : `${active} / ${total} role slots active`;
    const gate = this.host().claimLoadGate;
    return gate ? `${slots} · ${claimLoadGateLabel(gate)}` : slots;
  });
  readonly claimLoadGateLabel = claimLoadGateLabel;
  readonly claimLoadGateDetail = claimLoadGateDetail;
  readonly projectAccessSummary = computed(() => {
    const failed = this.failedProjectPreflights().length;
    if (failed) return `${failed} ${failed === 1 ? 'project block' : 'project blocks'}`;
    const policy = this.host().projectPolicy;
    if (!policy) return 'No project policy configured';
    if (policy.allowAllProjects) return 'All registered projects allowed';
    return `${policy.allowedProjectIds.length} selected projects allowed`;
  });
  readonly hostWorkSummary = computed(() => this.runSlotsLabel());
  readonly systemLoadSummary = computed(() => this.loadLabel() ?? 'System load not reported');

  latestAuthTransition(badge: ProviderAuthBadge) {
    return badge.history.at(-1) ?? null;
  }

  signInLabel(badge: ProviderAuthBadge): string | null { return providerSignInLabel(badge); }

  openSignIn(badge: ProviderAuthBadge): void {
    if (badge.provider === 'codex') this.codexSignIn.open({ ...signInTarget(badge, this.host().address), runnerId: this.host().clientId || badge.runnerId });
    else if (badge.provider === 'claude') this.claudeSignIn.open(claudeSignInTarget(badge, this.host().address));
  }

  readonly cliIcon = cliTypeIcon;
  cliLabel(t: CliType): string { return cliTypeLabel(t); }
  quotaTone(pct: number | null): MeterTone { return meterTone(pct); }

  emit(kind: HostActionKind): void {
    if (this.host().busyAction) return;
    this.action.emit({ kind, id: this.host().id });
  }

  isSectionExpanded(section: DetailSection): boolean {
    return this.expandedSections().includes(section);
  }

  toggleSection(section: DetailSection): void {
    this.expandedSections.update(sections => sections.includes(section)
      ? sections.filter(item => item !== section)
      : [...sections, section]);
  }

  requestSetup(): void {
    const host = this.host();
    if (host.role !== 'remote' || host.status === 'retired' || host.busyAction) return;
    this.setup.emit(host);
  }
}
