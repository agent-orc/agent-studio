import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { Observable, of, tap } from 'rxjs';
import type { ClientSummary } from '../../../models/task.model';
import type {
  HostActionKind,
  HostRampStrategy,
  HostTelemetrySeries,
  PurgeRetiredClientsResponse,
  ProviderRejectionDailyCount,
  RemoteRunnerLinkHealth,
  RemoteHost,
  TaskServerTelemetrySnapshot,
  TaskServerRunnerCapabilitySnapshot,
} from '../models/remote-host.model';
import type {
  HostReleaseDrift,
  HostReleaseIdentity,
  HostReleaseDriftSnapshot,
  StableReleaseIdentity,
} from '../models/host-release-drift';
import type { ClaimGateEvent } from '../models/claim-load-gate';
import { seedRemoteHosts } from './remote-hosts.seed';
import { projectRunHost } from '../models/run-host';
import type { RunHostStatus } from '../../../models/run-host.model';
import { ProviderAuthStatusService } from './provider-auth-status.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { AuthSessionState } from '../../../services/auth.service';
import { ReadStatus } from '../../../utils/first-load';

function sameRelease(left: HostReleaseIdentity | null | undefined,
  right: HostReleaseIdentity | null | undefined): boolean {
  return left?.releaseId === right?.releaseId && left?.version === right?.version
    && (left?.commit ?? null) === (right?.commit ?? null);
}

/** Keep the release and its verdict together when the two requests settle out of order. */
export function mergeReleaseReport(host: RemoteHost, drift: HostReleaseDrift): RemoteHost {
  if (host.release && sameRelease(host.release, drift.release)) {
    return { ...host, releaseDrift: drift };
  }
  const hostSeen = Date.parse(host.lastHeartbeatAt ?? '');
  const driftSeen = Date.parse(drift.lastSeenAt);
  if (Number.isFinite(hostSeen) && Number.isFinite(driftSeen)
      && hostSeen >= driftSeen) {
    return { ...host, releaseDrift: null };
  }
  return { ...host, releaseId: drift.release?.releaseId ?? host.releaseId,
    release: drift.release, releaseDrift: drift };
}

function mergeCapabilityRelease(host: RemoteHost,
  snapshot: TaskServerRunnerCapabilitySnapshot): Pick<RemoteHost, 'release' | 'releaseDrift' | 'releaseId'> {
  const release = snapshot.release ?? null;
  const drift = host.releaseDrift;
  const capabilitySeen = Date.parse(snapshot.lastSeenAt);
  const driftSeen = Date.parse(drift?.lastSeenAt ?? '');
  if (drift && Number.isFinite(capabilitySeen) && Number.isFinite(driftSeen)
      && capabilitySeen < driftSeen) {
    return { release: host.release ?? drift.release, releaseDrift: drift,
      releaseId: host.releaseId ?? drift.release?.releaseId ?? null };
  }
  return { release, releaseDrift: drift && sameRelease(release, drift.release) ? drift : null,
    releaseId: snapshot.release?.releaseId ?? snapshot.runnerVersion };
}

export interface RunnerInfrastructureFailure {
  taskKey: string;
  attempts: number;
  fingerprint: string;
  host: string;
  lastError: string;
}

/**
 * Registry + action service for the Remote-Hosts page (AGT-1921).
 *
 * The local profile seeds only its own machine. Remote hosts are discovered
 * from the client and capability registries; liveness comes from the real
 * client registry. Reload hydrates seen client ids from `GET /api/clients`,
 * so runner polling updates LastSeen and status.
 *
 * Lifecycle actions call the persisted client API. The local seed is not
 * treated as live telemetry.
 */
@Injectable({ providedIn: 'root' })
export class RemoteHostsService {
  /** The registry, newest snapshot wins. */
  readonly hosts = signal<RemoteHost[]>([]);
  readonly loading = signal<boolean>(false);
  readonly error = signal<string | null>(null);
  /** Whether the runners' slots in `hosts` come from an answer (AGT-5403); the seed is not one. */
  readonly slotsRead = new ReadStatus(() => this.refresh());
  readonly identityDiagnostics = signal<readonly ClientSummary[]>([]);
  /** The release every host row is measured against (AGT-2826). */
  readonly stableRelease = signal<StableReleaseIdentity | null>(null);
  readonly providerRefusals = signal<readonly ProviderRejectionDailyCount[]>([]);
  readonly interactiveUsage = signal<readonly import('../models/remote-host.model').RemoteChatUsage[]>([]);

  refreshInteractiveUsage(): void {
    this.http?.get<import('../models/remote-host.model').RemoteChatUsage[]>(
      '/api/runner/project-chat/usage').subscribe({
      next: rows => this.interactiveUsage.set(rows ?? []),
      error: () => this.interactiveUsage.set([]),
    });
  }
  readonly runnerInfrastructureFailures = signal<readonly RunnerInfrastructureFailure[]>([]);
  /** Claim gate stops and resumes, newest first; loaded when History opens. */
  readonly claimGateEvents = signal<readonly ClaimGateEvent[]>([]);

  loadClaimGateEvents(): void {
    if (!this.http) return;
    this.http.get<ClaimGateEvent[]>('/api/v1/management/claim-gate-events?days=14').subscribe({
      next: events => this.claimGateEvents.set(events ?? []),
      error: error => {
        this.claimGateEvents.set([]);
        this.log('claim-gate-events-hydrate-failed', { message: error?.message ?? 'unknown' });
      },
    });
  }

  private static readonly FRESH_CLIENT_MS = 90_000;
  private static readonly DEGRADED_CLIENT_MS = 5 * 60_000;
  /** Optional keeps direct-constructor pure tests and non-HTTP previews viable. */
  private readonly http = tryInjectHttpClient();
  private readonly providerAuth = tryInjectProviderAuthStatus();
  private readonly notifications = tryInjectNotificationService();
  private readonly auth = tryInjectAuthSession();
  private seed(): RemoteHost[] {
    return seedRemoteHosts(Date.now(), this.auth?.status()?.profile ?? 'local');
  }
  private capabilityRunnerIds = new Set<string>(['api-host']);
  /** Run hosts (F4) advertise no capabilities; they stay listed in the networked profile too. */
  private runHostIds = new Set<string>();
  private monolithClients: ClientSummary[] = [];

  /** Every mount revalidates live state; cached cards are never authoritative. */
  ensureLoaded(): void {
    this.reload();
  }

  /**
   * Refresh the compact live view without replacing a longer telemetry series
   * already loaded by the Execution Hosts page.
   */
  refresh(): void {
    if (this.hosts().length === 0) {
      this.hosts.set(this.seed().map(host => ({
        ...host,
        liveDataState: 'loading',
        telemetryLoading: false,
      })));
    }
    this.hydrateClientRegistry('1h', true);
  }

  reload(): void {
    this.loading.set(true);
    this.error.set(null);
    try {
      const current = this.hosts();
      this.hosts.set((current.length ? current : this.seed()).map(host => ({
        ...host,
        liveDataState: 'loading',
        telemetryLoading: false,
      })));
      this.log('loaded', { count: this.hosts().length });
      this.hydrateClientRegistry();
    } catch (e) {
      this.error.set('Failed to load the host registry.');
      this.log('load-failed', { message: (e as Error)?.message ?? 'unknown' });
      this.loading.set(false);
    }
  }

  private hydrateClientRegistry(
    telemetryWindow: '1h' | '14d' = '14d',
    preserveLongTelemetry = false,
  ): void {
    if (!this.http) {
      this.slotsRead.fail();
      this.hosts.update(hosts => hosts.map(host => ({ ...host, liveDataState: 'error' })));
      this.loading.set(false);
      return;
    }
    if (this.auth?.status()?.standaloneTaskServer) {
      this.hydrateCapabilityRegistry(true);
      this.hydrateReleaseDrift();
      this.hydrateProviderRefusals();
      this.hydrateRunnerInfrastructureFailures();
      return;
    }
    const startedAt = performance.now();
    this.http.get<ClientSummary[]>('/api/clients').subscribe({
      next: clients => {
        this.monolithClients = clients ?? [];
        this.identityDiagnostics.set((clients ?? []).filter(client => !!client.identityFileError));
        const byId = new Map((clients ?? []).map(client => [client.id, client]));
        const now = Date.now();
        this.hosts.update(hosts => {
          const projected = (this.auth?.status()?.profile === 'networked'
            ? hosts.filter(host => this.listed(host.clientId)) : hosts).map(host => {
          if (host.clientId === 'api-host' || host.clientId.startsWith('gate-ssh:')) return host;
          const client = byId.get(host.clientId);
          if (!client) return {
            ...host,
            status: 'offline' as const,
            stats: null,
            liveDataState: 'ready' as const,
            telemetryLoading: false,
          };
          if (client.kind === 'retired') {
            return projectClient(host, client, 'retired');
          }
          const seenAt = client.lastSeenAt;
          const seenMs = seenAt ? Date.parse(seenAt) : Number.NaN;
          const status = !seenAt || Number.isNaN(seenMs)
            ? 'offline'
            : now - seenMs <= RemoteHostsService.FRESH_CLIENT_MS
              ? 'online'
              : now - seenMs <= RemoteHostsService.DEGRADED_CLIENT_MS
                ? 'degraded'
                : 'offline';
          const projectedHost = projectClient(host, client, client.drainRequestedAt ? 'draining' : status);
          return preserveLongTelemetry && host.telemetry?.window === '14d'
            ? { ...projectedHost, stats: host.stats, telemetry: host.telemetry }
            : projectedHost;
          });
          const known = new Set(projected.map(host => host.clientId));
          const discovered = (this.auth?.status()?.profile === 'networked' ? [] : clients ?? [])
            .filter(client => !known.has(client.id) && isRunnerIdentity(client))
            .map(client => projectClient({
              id: client.id, name: client.displayName, role: 'remote', address: null, clientId: client.id,
              status: 'offline', os: 'Remote runner', lastHeartbeatAt: null, uptimeLabel: null,
              capabilities: [], cliQuotas: [], stats: null, liveDataState: 'ready',
            }, client, client.kind === 'retired' ? 'retired' : client.drainRequestedAt ? 'draining' : statusFor(client.lastSeenAt, now)));
          return [...projected, ...discovered];
        });
        this.loading.set(false);
        this.log('clients-hydrated', {
          clients: clients?.length ?? 0,
          durationMs: Math.round(performance.now() - startedAt),
        });
        for (const host of this.hosts().filter(host =>
          byId.has(host.clientId) && host.status !== 'retired' && !host.identityFileError)) {
          this.patch(host.id, current => preserveLongTelemetry && current.telemetry?.window === '14d'
            ? { ...current, telemetryLoading: true }
            : { ...current, stats: null, telemetry: null, telemetryLoading: true });
          this.hydrateTelemetry(host.id, host.clientId, telemetryWindow, preserveLongTelemetry);
        }
        this.hydrateCapabilityRegistry();
        this.hydrateRunHosts();
        this.hydrateLinkHealth();
        this.hydrateReleaseDrift();
        this.hydrateProviderRefusals();
        this.hydrateRunnerInfrastructureFailures();
      },
      error: error => {
        this.identityDiagnostics.set([]);
        this.slotsRead.fail();
        this.hosts.update(hosts => hosts.map(host => ({ ...host, liveDataState: 'error' })));
        this.loading.set(false);
        this.error.set('Live host status is temporarily unavailable.');
        this.log('clients-hydrate-failed', {
          message: error?.message ?? 'unknown',
          durationMs: Math.round(performance.now() - startedAt),
        });
      },
    });
  }

  private hydrateProviderRefusals(): void {
    if (!this.http) return;
    this.http.get<ProviderRejectionDailyCount[]>('/api/v1/management/provider-refusals?days=14').subscribe({
      next: refusals => this.providerRefusals.set(refusals ?? []),
      error: error => {
        this.providerRefusals.set([]);
        this.log('provider-refusals-hydrate-failed', { message: error?.message ?? 'unknown' });
      },
    });
  }

  private hydrateRunnerInfrastructureFailures(): void {
    if (!this.http) return;
    this.http.get<RunnerInfrastructureFailure[]>('/api/v1/management/runner-infrastructure-failures').subscribe({
      next: failures => this.runnerInfrastructureFailures.set(failures ?? []),
      error: error => {
        this.runnerInfrastructureFailures.set([]);
        this.log('runner-infrastructure-failures-hydrate-failed', { message: error?.message ?? 'unknown' });
      },
    });
  }

  // A slow poll may finish after a later refresh has already reported a different fleet.
  private capabilityPoll = 0;
  private settledCapabilityPoll = 0;
  private readonly lastPollBeforeCliConfirmation = new Map<string, number>();

  private hydrateCapabilityRegistry(standalone = false): void {
    if (!this.http) return;
    if (this.capabilityPoll === this.settledCapabilityPoll) this.lastPollBeforeCliConfirmation.clear();
    const poll = ++this.capabilityPoll;
    this.http.get<TaskServerRunnerCapabilitySnapshot[]>('/api/v1/management/remote-hosts').subscribe({
      next: response => {
        if (poll < this.settledCapabilityPoll) return;
        this.settledCapabilityPoll = poll;
        const snapshots = standalone ? (response ?? []).filter(snapshot => snapshot.instanceId
          && Number.isFinite(Date.parse(snapshot.lastSeenAt))) : response;
        if (standalone) {
          this.loading.set(false);
          this.error.set(null);
        }
        this.providerAuth?.ingest(snapshots ?? []);
        this.capabilityRunnerIds = new Set([...(snapshots ?? []).map(snapshot => snapshot.runnerId), 'api-host']);
        const now = Date.now();
        this.hosts.update(hosts => {
          const projected = this.auth?.status()?.profile === 'networked'
            ? hosts.filter(host => this.listed(host.clientId))
            : [...hosts];
          for (const snapshot of snapshots ?? []) {
            const index = projected.findIndex(host =>
              host.clientId === snapshot.runnerId || host.id === snapshot.runnerId);
            const current = index >= 0 ? projected[index] : {
              id: snapshot.runnerId,
              name: snapshot.name,
              role: 'remote' as const,
              serviceRole: serviceRole(snapshot),
              address: null,
              clientId: snapshot.runnerId,
              status: 'offline' as const,
              os: 'Remote runner',
              lastHeartbeatAt: null,
              uptimeLabel: null,
              capabilities: [],
              cliQuotas: [],
              stats: null,
            };
            const lastSeenMs = Date.parse(snapshot.lastSeenAt);
            const heartbeatFresh = Number.isFinite(lastSeenMs)
              && now - lastSeenMs <= RemoteHostsService.DEGRADED_CLIENT_MS;
            const capabilityDegraded = snapshot.capabilities.some(capability =>
              !(serviceRole(snapshot) === 'review' && capability.key.startsWith('git:push'))
              && !(serviceRole(snapshot) === 'review' && capability.key === 'git:workflow-push')
              && (!capability.isFresh || capability.healthState !== 'healthy' || capability.advertisedStatus !== 'ready'));
            const reviewPlaneAlarm = snapshot.telemetry?.reviewPlane?.sustainedThrottling === true;
            const hostDraining = snapshot.hostAdmission.admissionState !== 'open';
            const staleForCli = current.capacityHostId === snapshot.hostId
              && poll <= (this.lastPollBeforeCliConfirmation.get(snapshot.hostId) ?? 0);
            const telemetryAt = snapshot.telemetry ? Date.parse(snapshot.telemetry.observedAt) : Number.NaN;
            const telemetryFresh = snapshot.telemetry && Number.isFinite(telemetryAt)
              && now - telemetryAt <= RemoteHostsService.DEGRADED_CLIENT_MS
              && heartbeatFresh;
            const status = current.identityFileError
              ? 'offline'
              : hostDraining
              ? 'draining'
              : !heartbeatFresh
                ? standalone ? 'offline' : current.status
                : capabilityDegraded || reviewPlaneAlarm
                  ? 'degraded'
                  : standalone || current.status === 'offline' ? 'online' : current.status;
            const stats = telemetryFresh && snapshot.telemetry
              ? telemetryStats(snapshot.telemetry)
              : status === 'offline' ? null : current.stats;
            const gitPush = snapshot.capabilities.find(capability => capability.key === 'git:push');
            const gitWorkflowPush = snapshot.capabilities.find(
              capability => capability.key === 'git:workflow-push',
            );
            const gitPushStatus = gitPush && gitPush.advertisedStatus !== 'ready'
              ? 'read-only' as const
              : gitWorkflowPush?.advertisedStatus === 'ready-no-workflow-scope'
                ? 'ready-no-workflow-scope' as const
                : gitWorkflowPush?.advertisedStatus === 'ready' || gitPush?.advertisedStatus === 'ready'
                  ? 'ready' as const
                  : current.gitPushStatus;
            const next: RemoteHost = {
              ...current,
              name: snapshot.name,
              serviceRole: serviceRole(snapshot),
              status: staleForCli ? current.status : status,
              ...(standalone ? { liveDataState: 'ready' as const } : {}),
              lastHeartbeatAt: snapshot.lastSeenAt,
              ...mergeCapabilityRelease(current, snapshot),
              runnerInstanceId: snapshot.instanceId,
              runnerProtocolVersion: snapshot.protocolVersion,
              capabilityHealth: snapshot.capabilities,
              pinnedCodingProviders: snapshot.pinnedCodingProviders ?? [],
              heldCapabilities: snapshot.heldCapabilities ?? [],
              providerAuthorizationVetoes: snapshot.providerAuthorizationVetoes ?? [],
              capabilities: snapshot.capabilities.map(capability =>
                capability.version ? `${capability.key} ${capability.version}` : capability.key),
              gitPushStatus,
              gitPushDetail: gitWorkflowPush?.detail ?? gitPush?.detail ?? current.gitPushDetail,
              gitPushCheckedAt:
                gitWorkflowPush?.advertisedAt ?? gitPush?.advertisedAt ?? current.gitPushCheckedAt,
              hostAdmission: staleForCli ? current.hostAdmission : snapshot.hostAdmission,
              capacityHostId: snapshot.hostId,
              runtimeCapacity: snapshot.runtimeCapacity ?? current.runtimeCapacity ?? null,
              effectiveMaxParallelism:
                snapshot.effectiveMaxParallelism !== undefined
                  ? snapshot.effectiveMaxParallelism
                  : current.effectiveMaxParallelism ?? null,
              roleMaxParallelism:
                snapshot.roleMaxParallelism !== undefined
                  ? snapshot.roleMaxParallelism
                  : current.roleMaxParallelism ?? null,
              reviewPlane: snapshot.telemetry
                ? snapshot.telemetry.reviewPlane ?? null
                : current.reviewPlane ?? null,
              restartedAt: snapshot.restartedAt ?? null,
              reviewsLost: snapshot.reviewsLost ?? 0,
              reviewRestarts: snapshot.reviewRestarts ?? [],
              installedClis: snapshot.installedClis ?? current.installedClis ?? [],
              cliUpdate: staleForCli ? current.cliUpdate : snapshot.cliUpdate ?? current.cliUpdate ?? null,
              runtimeCapacityAppliedAt:
                snapshot.runtimeCapacityAppliedAt !== undefined
                  ? snapshot.runtimeCapacityAppliedAt
                  : current.runtimeCapacityAppliedAt ?? null,
              runtimeCapacityAppliedVersion:
                snapshot.runtimeCapacityAppliedVersion !== undefined
                  ? snapshot.runtimeCapacityAppliedVersion
                  : current.runtimeCapacityAppliedVersion ?? null,
              projectPolicy: snapshot.projectPolicy !== undefined
                ? snapshot.projectPolicy
                : current.projectPolicy ?? null,
              taskServerConnection: snapshot.telemetry
                ? taskServerConnection(snapshot.telemetry)
                : current.taskServerConnection ?? null,
              activeTaskCount: snapshot.telemetry?.activeSlots ?? current.activeTaskCount,
              claimLoadGate: telemetryFresh ? snapshot.telemetry?.claimLoadGate ?? null : null,
              oneShotClaimRoute: telemetryFresh ? snapshot.telemetry?.oneShotClaimRoute ?? null : null,
              stats,
            };
            if (index >= 0) projected[index] = next;
            else projected.push(next);
          }
          return projected;
        });
        this.slotsRead.succeed();
        this.log('capabilities-hydrated', { runners: snapshots?.length ?? 0 });
      },
      error: error => {
        if (poll < this.settledCapabilityPoll) return;
        this.settledCapabilityPoll = poll;
        if (standalone) {
          this.hosts.update(hosts => hosts.map(host => ({ ...host, liveDataState: 'error' })));
          this.loading.set(false);
          this.error.set('Live host status is temporarily unavailable.');
        } else if (error?.status === 404 && this.auth?.status()?.profile === 'networked') {
          this.hydrateNetworkedMonolithRunners();
          return;
        }
        this.slotsRead.fail();
        this.log('capabilities-hydrate-failed', { message: error?.message ?? 'unknown' });
      },
    });
  }

  /**
   * F4: a run host claims deploy jobs and sends no claim heartbeat, so its row
   * comes from the run-host directory: last claim, last report, reachability.
   */
  private hydrateRunHosts(): void {
    this.http?.get<RunHostStatus[]>('/api/deploy/run-hosts').subscribe({
      next: runHosts => {
        this.runHostIds = new Set((runHosts ?? []).map(host => host.id));
        this.hosts.update(hosts => {
          const next = [...hosts];
          for (const runHost of runHosts ?? []) {
            const index = next.findIndex(host => host.clientId === runHost.id || host.id === runHost.id);
            const projected = projectRunHost(index >= 0 ? next[index] : undefined, runHost);
            if (index >= 0) next[index] = projected;
            else next.push(projected);
          }
          return next;
        });
        this.log('run-hosts-hydrated', { runHosts: runHosts?.length ?? 0 });
      },
      error: error => this.log('run-hosts-hydrate-failed', { message: error?.message ?? 'unknown' }),
    });
  }

  private listed(clientId: string): boolean {
    return clientId.startsWith('gate-ssh:') || this.capabilityRunnerIds.has(clientId) || this.runHostIds.has(clientId);
  }

  /** Legacy networked monoliths expose enrolled runners but no Task Server capability route. */
  private hydrateNetworkedMonolithRunners(): void {
    this.http?.get<{ id: string; name: string; revokedAt?: string | null }[]>('/api/auth/runners').subscribe({
      next: runners => {
        const enrolled = new Map((runners ?? []).filter(runner => !runner.revokedAt)
          .map(runner => [runner.id, runner]));
        // A monolith enrollment inserts a client identity before its daemon polls.
        const observed = this.monolithClients.filter(client => enrolled.has(client.id)
          && !this.runHostIds.has(client.id)
          && (client.runnerDaemonState || client.runnerLastClaimAt || client.kind === 'retired'));
        this.capabilityRunnerIds = new Set(observed.map(client => client.id));
        const now = Date.now();
        this.hosts.update(current => [...current.filter(host => host.clientId === 'api-host'
          || host.clientId.startsWith('gate-ssh:') || this.runHostIds.has(host.clientId)), ...observed.map(client => {
          const runner = enrolled.get(client.id)!;
          return projectClient({
            id: client.id, name: runner.name, role: 'remote', address: null,
            clientId: client.id, serviceRole: /review/i.test(runner.name) ? 'review' : 'coding',
            status: 'offline', os: 'Remote runner', lastHeartbeatAt: null,
            uptimeLabel: null, capabilities: [], cliQuotas: [], stats: null,
          }, client, client.kind === 'retired' ? 'retired'
            : client.drainRequestedAt ? 'draining' : statusFor(client.lastSeenAt, now));
        })]);
        this.slotsRead.succeed();
      },
      error: error => {
        this.slotsRead.fail();
        this.log('monolith-runners-hydrate-failed', { message: error?.message ?? 'unknown' });
      },
    });
  }

  /**
   * The server owns the host-versus-Stable comparison so the page and the
   * operator-feed alarm can never disagree. A failure here leaves the release
   * column unmarked rather than inventing a verdict.
   */
  private hydrateReleaseDrift(): void {
    if (!this.http) return;
    this.http.get<HostReleaseDriftSnapshot>('/api/v1/management/host-releases').subscribe({
      next: snapshot => {
        this.stableRelease.set(snapshot?.stable ?? null);
        const byRunner = new Map((snapshot?.hosts ?? []).map(drift => [drift.runnerId, drift]));
        this.hosts.update(hosts => hosts.map(host => {
          const drift = byRunner.get(host.clientId) ?? byRunner.get(host.id);
          return drift
            ? mergeReleaseReport(host, drift)
            : { ...host, releaseDrift: null };
        }));
        this.log('release-drift-hydrated', {
          hosts: snapshot?.hosts?.length ?? 0,
          behind: snapshot?.behindCount ?? 0,
        });
      },
      error: error => this.log('release-drift-hydrate-failed', { message: error?.message ?? 'unknown' }),
    });
  }

  private hydrateLinkHealth(): void {
    if (!this.http) return;
    this.http.get<RemoteRunnerLinkHealth[]>('/api/v1/management/links').subscribe({
      next: links => {
        this.providerAuth?.links.set(links ?? []);
        this.hosts.update(hosts => hosts.map(host => {
          const link = (links ?? []).find(item => item.runnerId.toLowerCase() === host.clientId.toLowerCase());
          if (!link) return host;
          const status = host.status === 'retired' || host.status === 'draining'
            ? host.status
            : ['down', 'reconnecting', 'paused'].includes(link.state) ? 'offline'
              : ['connecting', 'degraded'].includes(link.state) ? 'degraded'
                : host.status === 'offline' ? 'online' : host.status;
          return { ...host, status, runnerLink: link, lastHeartbeatAt: link.lastHeartbeatAt ?? host.lastHeartbeatAt };
        }));
      },
      error: error => this.log('link-health-hydrate-failed', { message: error?.message ?? 'unknown' }),
    });
  }

  private hydrateTelemetry(
    hostId: string,
    clientId: string,
    telemetryWindow: '1h' | '14d' = '14d',
    preserveLongTelemetry = false,
  ): void {
    if (!this.http) return;
    const startedAt = performance.now();
    this.http.get<HostTelemetrySeries>(
      `/api/clients/${encodeURIComponent(clientId)}/telemetry?window=${telemetryWindow}`,
    ).subscribe({
      next: telemetry => {
        this.patch(hostId, host => {
          const latest = telemetry.points.at(-1);
          const fresh = latest && Date.now() - Date.parse(latest.timestamp) <= RemoteHostsService.DEGRADED_CLIENT_MS
            && host.status !== 'offline' && host.status !== 'retired';
          const stats = fresh
            ? {
                cpuCores: latest.cpuCores || 0,
                cpuModel: 'reported by daemon',
                cpuLoadPct: latest.cpuPercent ?? 0,
                ramTotalMb: latest.memoryTotalBytes ? latest.memoryTotalBytes / 1024 / 1024 : 0,
                ramFreeMb: latest.memoryTotalBytes && latest.memoryUsedBytes !== null
                  ? (latest.memoryTotalBytes - latest.memoryUsedBytes) / 1024 / 1024
                  : 0,
                diskTotalGb: 0,
                diskFreeGb: 0,
            }
            : null;
          const nextTelemetry = preserveLongTelemetry && host.telemetry?.window === '14d'
            ? mergeRecentTelemetry(host.telemetry, telemetry)
            : telemetry;
          const diskPressureReason = fresh
            ? telemetry.findings.find(finding => finding.kind === 'disk-pressure' && finding.isActive)?.detail
            : null;
          return { ...host, stats, telemetry: nextTelemetry, telemetryLoading: false, diskPressureReason };
        });
        this.log('telemetry-hydrated', { hostId, points: telemetry.points.length, findings: telemetry.findings.length,
          durationMs: Math.round(performance.now() - startedAt) });
      },
      error: error => {
        this.patch(hostId, host => ({ ...host, stats: null, telemetry: null, telemetryLoading: false, diskPressureReason: null }));
        this.log('telemetry-hydrate-failed', { hostId, message: error?.message ?? 'unknown',
          durationMs: Math.round(performance.now() - startedAt) });
      },
    });
  }

  reprobe(id: string): void {
    const host = this.hosts().find(item => item.id === id);
    if (!host || host.busyAction || !this.http) return;
    this.log('reprobe-requested', { hostId: id });
    this.patch(id, item => ({ ...item, busyAction: 'reprobe' }));
    this.http.post(`/api/clients/${encodeURIComponent(host.clientId)}/runner-project-preflights/invalidate`, {}).subscribe({
      next: () => {
        this.patch(id, item => ({ ...item, busyAction: null }));
        this.reload();
      },
      error: error => this.actionFailed(id, error),
    });
  }

  /** AGT-3840: ask one role to re-probe one capability; it answers on its next claim. */
  reprobeCapability(id: string, capability: string): void {
    const host = this.hosts().find(item => item.id === id);
    if (!host || host.busyAction || !this.http) return;
    this.log('capability-reprobe-requested', { hostId: id, capability });
    this.patch(id, item => ({ ...item, busyAction: 'reprobe' }));
    this.http.post(
      `/api/v1/management/remote-hosts/${encodeURIComponent(host.clientId)}/capabilities/reprobe`,
      { capability },
    ).subscribe({
      next: () => {
        this.patch(id, item => ({ ...item, busyAction: null }));
        this.reload();
      },
      error: error => this.actionFailed(id, error),
    });
  }

  reconnect(id: string): void {
    const host = this.hosts().find(item => item.id === id || item.clientId === id);
    if (!host || host.busyAction || !this.http) return;
    this.patch(host.id, item => ({ ...item, busyAction: 'reconnect' }));
    this.http.post<RemoteRunnerLinkHealth>(
      `/api/v1/management/links/${encodeURIComponent(host.clientId)}/reconnect`,
      {},
    ).subscribe({
      next: result => {
        this.patch(host.id, item => ({ ...item, busyAction: null }));
        this.notifications?.success(
          `Current runner link state: ${result.state}; attempt ${result.attempt}.`,
          `${host.name} reconnect started`,
        );
        this.reload();
      },
      error: error => this.actionFailed(host.id, error),
    });
  }

  pauseLink(id: string): void { this.linkAction(id, 'pause-link', 'pause'); }
  resumeLink(id: string): void { this.linkAction(id, 'resume-link', 'resume'); }

  private linkAction(id: string, busy: 'pause-link' | 'resume-link', action: 'pause' | 'resume'): void {
    const host = this.hosts().find(item => item.id === id || item.clientId === id);
    if (!host || host.busyAction || !this.http) return;
    this.patch(host.id, item => ({ ...item, busyAction: busy }));
    this.http.post<RemoteRunnerLinkHealth>(
      `/api/v1/management/links/${encodeURIComponent(host.clientId)}/${action}`, {},
    ).subscribe({
      next: link => {
        this.patch(host.id, item => ({ ...item, runnerLink: link, busyAction: null }));
        this.notifications?.success(`Runner link is ${link.state}.`, `${host.name} link ${action}d`);
      },
      error: error => this.actionFailed(host.id, error),
    });
  }

  /** Ask a host to finish current work and stop taking more. */
  drain(id: string): void {
    this.postAction(id, 'drain', `/api/clients/${encodeURIComponent(this.clientId(id))}/drain`);
  }

  /** End a drain or a pause after failed preparations: the host takes new work again. */
  resume(id: string): void {
    this.postAction(id, 'resume', `/api/clients/${encodeURIComponent(this.clientId(id))}/resume`);
  }

  updateClis(id: string): void {
    this.cliAction(id, 'update-clis');
  }

  cancelCliUpdate(id: string): void {
    this.cliAction(id, 'cancel-cli-update');
  }

  private cliAction(id: string, action: 'update-clis' | 'cancel-cli-update'): void {
    const hostId = this.hosts().find(item => item.id === id)?.capacityHostId;
    if (!hostId || !this.http || this.hosts().some(item => item.capacityHostId === hostId && item.busyAction)) return;

    // The coding and review roles share one host drain and one CLI update.
    const patchRoles = (apply: (role: RemoteHost) => RemoteHost) =>
      this.hosts.update(hosts => hosts.map(role => role.capacityHostId === hostId ? apply(role) : role));
    patchRoles(role => ({ ...role, busyAction: action }));
    const cancel = action === 'cancel-cli-update';
    this.http.post<NonNullable<RemoteHost['cliUpdate']>>(
      `/api/v1/management/remote-hosts/${encodeURIComponent(hostId)}/cli-update${cancel ? '/cancel' : ''}`, {},
    ).subscribe({
      next: update => {
        // Reads already in flight can still carry the previous admission and CLI state.
        if (this.capabilityPoll > this.settledCapabilityPoll) {
          this.lastPollBeforeCliConfirmation.set(hostId, this.capabilityPoll);
        }
        patchRoles(role => {
          const status = cancel && role.status === 'draining' ? 'online'
            : !cancel && role.status === 'online' ? 'draining' : role.status;
          return { ...role, cliUpdate: update, busyAction: null, status };
        });
      },
      error: error => {
        patchRoles(role => role.busyAction === action ? { ...role, busyAction: null } : role);
        this.reportActionFailure(id, error);
      },
    });
  }

  /** Drain immediately and retire only after the daemon reports zero active slots. */
  retire(id: string): void {
    this.postAction(id, 'retire', `/api/clients/${encodeURIComponent(this.clientId(id))}/retire`);
  }

  revive(id: string): void {
    this.postAction(id, 'revive', `/api/clients/${encodeURIComponent(this.clientId(id))}/revive`);
  }

  /**
   * Persist the host's central capacity targets. The record is owned either by
   * the standalone Task Server (versioned, optimistic concurrency) or by the
   * monolith's client identity (unversioned, version 0); the write goes to
   * whichever server produced the record this row is showing.
   *
   * A host with no published ceiling at all is a valid starting point, not an
   * error: the client-identity route creates the record, so the host row can
   * offer a "set a ceiling" form instead of a dead end.
   */
  setCapacity(
    id: string,
    maxParallelism: number,
    targetLoadPercent: number,
    rampStrategy: HostRampStrategy,
  ): void {
    const current = this.hosts().find(host => host.id === id);
    if (!current || current.busyAction || !this.http) return;
    const capacity = current.runtimeCapacity;

    const hostId = current.capacityHostId;
    if (!capacity || !hostId || capacity.version < 1) {
      this.setClientCapacity(current, maxParallelism, targetLoadPercent, rampStrategy);
      return;
    }

    this.patch(id, host => ({ ...host, busyAction: 'capacity' }));
    this.http.put<NonNullable<RemoteHost['runtimeCapacity']>>(
      `/api/v1/hosts/${encodeURIComponent(hostId)}/runtime-capacity`,
      {
        maxParallelism,
        targetLoadPercent,
        rampStrategy,
        expectedVersion: capacity.version,
      },
    ).subscribe({
      next: updated => {
        this.hosts.update(hosts => hosts.map(host =>
          host.capacityHostId === hostId
            ? {
                ...host,
                runtimeCapacity: updated,
                busyAction: host.id === id ? null : host.busyAction,
              }
            : host));
        this.log('capacity-saved', {
          hostId,
          maxParallelism,
          targetLoadPercent,
          rampStrategy,
        });
      },
      error: error => this.actionFailed(id, error),
    });
  }

  /** Monolith write path: capacity lives on the host's client identity. */
  private setClientCapacity(
    current: RemoteHost,
    maxParallelism: number,
    targetLoadPercent: number,
    rampStrategy: HostRampStrategy,
  ): void {
    if (!this.http) return;
    this.patch(current.id, host => ({ ...host, busyAction: 'capacity' }));
    this.http.put<ClientSummary>(
      `/api/clients/${encodeURIComponent(current.clientId)}/runner-capacity`,
      { maxParallelism, targetLoadPercent, rampStrategy },
    ).subscribe({
      next: client => {
        this.patch(current.id, host => ({
          ...host,
          ...clientCapacity(host, client),
          availableSlots: client.runnerAvailableSlots ?? host.availableSlots,
          busyAction: null,
        }));
        this.log('capacity-saved', {
          hostId: current.clientId,
          maxParallelism,
          targetLoadPercent,
          rampStrategy,
        });
      },
      error: error => this.actionFailed(current.id, error),
    });
  }

  /** Persist host-to-project claim admission in the Task Server. */
  setProjectPolicy(
    id: string,
    allowAllProjects: boolean,
    allowedProjectIds: readonly string[],
    expectedVersion: number,
  ): void {
    const current = this.hosts().find(host => host.id === id);
    const hostId = current?.capacityHostId;
    if (!current || current.busyAction || !hostId || !this.http) return;
    this.patch(id, host => ({ ...host, busyAction: 'project-policy' }));
    this.http.put<NonNullable<RemoteHost['projectPolicy']>>(
      `/api/v1/hosts/${encodeURIComponent(hostId)}/project-policy`,
      { allowAllProjects, allowedProjectIds, expectedVersion },
    ).subscribe({
      next: updated => {
        this.hosts.update(hosts => hosts.map(host =>
          host.capacityHostId === hostId
            ? {
                ...host,
                projectPolicy: updated,
                busyAction: host.id === id ? null : host.busyAction,
              }
            : host));
        this.log('project-policy-saved', {
          hostId,
          allowAllProjects,
          allowedProjectIds,
        });
      },
      error: error => this.actionFailed(id, error),
    });
  }

  permanentlyDelete(id: string): void {
    const host = this.hosts().find(item => item.id === id);
    if (!host || !this.http) return;
    this.patch(id, item => ({ ...item, busyAction: 'delete' }));
    this.http.delete(`/api/clients/${encodeURIComponent(host.clientId)}/permanent`).subscribe({
      next: () => this.hosts.update(items => items.filter(item => item.id !== id)),
      error: error => this.actionFailed(id, error),
    });
  }

  /**
   * Bulk cleanup for retired leftovers (e2e runs leave many behind). A dry
   * run (the default) never mutates state; it only reports which candidates
   * are eligible so the caller can preview before applying. An applied purge
   * removes every deleted candidate from the registry so the header counts
   * update without a reload.
   */
  purgeRetired(prefix: string, dryRun: boolean): Observable<PurgeRetiredClientsResponse> {
    if (!this.http) return of({ dryRun, candidates: [], deletedCount: 0 });
    return this.http.post<PurgeRetiredClientsResponse>('/api/clients/retired/purge', { prefix, dryRun }).pipe(
      tap(result => {
        this.log('purge', { prefix, dryRun, deletedCount: result.deletedCount });
        if (result.dryRun || result.deletedCount === 0) return;
        const deletedClientIds = new Set(
          result.candidates.filter(candidate => candidate.deleted).map(candidate => candidate.id));
        this.hosts.update(hosts => hosts.filter(host => !deletedClientIds.has(host.clientId)));
      }),
    );
  }

  /**
   * Apply an action optimistically: flag the row busy, then commit the change
   * after a short simulated delay. Concurrent actions on the same host are
   * ignored while one is in flight.
   */
  private postAction(id: string, kind: HostActionKind, url: string): void {
    const current = this.hosts().find((h) => h.id === id);
    if (!current || current.busyAction || !this.http) return;

    this.log('action', { kind, hostId: id });
    this.patch(id, (host) => ({ ...host, busyAction: kind }));

    this.http.post<ClientSummary>(url, {}).subscribe({
      next: () => {
        this.patch(id, host => ({ ...host, busyAction: null }));
        this.log('action-applied', { kind, hostId: id });
        this.reload();
      },
      error: error => this.actionFailed(id, error),
    });
  }

  private actionFailed(id: string, error: unknown): void {
    this.patch(id, host => ({ ...host, busyAction: null }));
    this.reportActionFailure(id, error);
  }

  private reportActionFailure(id: string, error: unknown): void {
    this.error.set('The host lifecycle change could not be saved. Nothing was changed.');
    this.log('action-failed', { hostId: id, message: (error as { message?: string })?.message ?? 'unknown' });
  }

  private clientId(id: string): string { return this.hosts().find(host => host.id === id)?.clientId ?? id; }

  private patch(id: string, apply: (host: RemoteHost) => RemoteHost): void {
    this.hosts.update((list) => list.map((h) => (h.id === id ? apply(h) : h)));
  }

  private log(event: string, detail: Record<string, unknown>): void {
    // Stable event names so the browser log reads as a domain feed while the
    // real backend command surface is still being built.
    console.info(`[remote-hosts] ${event}`, { event: `remote-host.${event}`, ...detail });
  }
}

function telemetryStats(telemetry: TaskServerTelemetrySnapshot): NonNullable<RemoteHost['stats']> {
  return {
    ramTotalMb: (telemetry.memoryTotalBytes ?? 0) / 1024 / 1024,
    ramFreeMb: Math.max(0, ((telemetry.memoryTotalBytes ?? 0) - (telemetry.memoryUsedBytes ?? 0)) / 1024 / 1024),
    cpuCores: telemetry.cpuCores,
    cpuModel: 'reported by daemon',
    cpuLoadPct: telemetry.cpuPercent ?? 0,
    diskTotalGb: (telemetry.diskTotalBytes ?? 0) / 1024 / 1024 / 1024,
    diskFreeGb: (telemetry.diskFreeBytes ?? 0) / 1024 / 1024 / 1024,
  };
}

function taskServerConnection(
  telemetry: TaskServerTelemetrySnapshot,
): NonNullable<RemoteHost['taskServerConnection']> {
  return {
    status: telemetry.taskServerConnectionStatus ?? 'unknown',
    observedAt: telemetry.taskServerConnectionObservedAt ?? null,
    failureStartedAt: telemetry.taskServerConnectionFailureStartedAt ?? null,
    consecutiveFailures: telemetry.taskServerConnectionConsecutiveFailures ?? 0,
    escalatedAt: telemetry.taskServerConnectionEscalatedAt ?? null,
    lastError: telemetry.taskServerConnectionLastError ?? null,
    lastRecoveredAt: telemetry.taskServerConnectionLastRecoveredAt ?? null,
  };
}

function statusFor(lastSeenAt: string | null, now: number): RemoteHost['status'] {
  const seen = lastSeenAt ? Date.parse(lastSeenAt) : Number.NaN;
  if (Number.isNaN(seen) || now - seen > 5 * 60_000) return 'offline';
  return now - seen <= 90_000 ? 'online' : 'degraded';
}

function projectClient(host: RemoteHost, client: ClientSummary, status: RemoteHost['status']): RemoteHost {
  return {
    ...host, status, lastHeartbeatAt: client.lastSeenAt, stats: null, telemetry: null,
    liveDataState: 'ready', telemetryLoading: status !== 'retired' && !client.identityFileError,
    identityFileError: client.identityFileError ?? null,
    identityRestoreHint: client.identityRestoreHint ?? null,
    gitPushStatus: client.runnerGitStatus ?? null, gitPushDetail: client.runnerGitDetail ?? null,
    gitPushCheckedAt: client.runnerGitCheckedAt ?? null,
    projectPreflights: client.runnerProjectPreflights ?? [],
    daemonState: status === 'offline' || status === 'retired' ? 'stopped' : client.runnerDaemonState ?? 'running',
    lastClaimAt: client.runnerLastClaimAt ?? null, activeTaskCount: client.runnerActiveSlots ?? 0,
    availableSlots: client.runnerAvailableSlots ?? 0, retireRequestedAt: client.retireRequestedAt ?? null,
    codingPause: status === 'retired' ? null : client.codingPause ?? null,
    ...clientCapacity(host, client),
  };
}

/**
 * The monolith keeps host capacity on the client identity. Project it into the
 * same shape the standalone Task Server returns so the host row has one capacity
 * concept regardless of which server answers. Version 0 marks the unversioned
 * client-identity record; {@link RemoteHostsService.setCapacity} uses it to pick
 * the write route. The Task Server projection runs afterwards and wins when it
 * carries a record of its own.
 *
 * A record that already came from the Task Server (version >= 1) is never
 * replaced here. The /api/clients poll repeats on every reload, so overwriting
 * it would silently demote the row to version 0 and send the next save to the
 * monolith route - losing the optimistic-concurrency check. Only the
 * daemon-reported adoption telemetry is merged in from the client identity.
 */
function clientCapacity(host: RemoteHost, client: ClientSummary): Partial<RemoteHost> {
  const taskServerOwned = (host.runtimeCapacity?.version ?? 0) >= 1;
  if (taskServerOwned) {
    return {
      runtimeCapacity: host.runtimeCapacity,
      effectiveMaxParallelism: client.runnerEffectiveMaxParallelism ?? host.effectiveMaxParallelism ?? null,
      runtimeCapacityAppliedAt:
        client.runnerEffectiveMaxParallelismAppliedAt ?? host.runtimeCapacityAppliedAt ?? null,
      runtimeCapacityAppliedVersion: host.runtimeCapacityAppliedVersion ?? null,
    };
  }
  if (client.runnerDesiredMaxParallelism === null
    || client.runnerDesiredMaxParallelism === undefined) {
    return {
      runtimeCapacity: host.runtimeCapacity ?? null,
      effectiveMaxParallelism: client.runnerEffectiveMaxParallelism ?? host.effectiveMaxParallelism ?? null,
    };
  }
  return {
    runtimeCapacity: {
      hostId: client.id,
      maxParallelism: client.runnerDesiredMaxParallelism,
      targetLoadPercent: client.runnerTargetLoadPercent ?? 80,
      rampStrategy: client.runnerRampStrategy ?? 'balanced',
      version: 0,
      updatedAt: client.runnerCapacityUpdatedAt ?? client.lastSeenAt ?? '',
    },
    effectiveMaxParallelism: client.runnerEffectiveMaxParallelism ?? null,
    runtimeCapacityAppliedAt: client.runnerEffectiveMaxParallelismAppliedAt ?? null,
    runtimeCapacityAppliedVersion: null,
  };
}

function isRunnerIdentity(client: ClientSummary): boolean {
  return client.kind === 'retired' || !!client.runnerGitStatus || /runner|host/i.test(`${client.id} ${client.displayName}`);
}

function serviceRole(snapshot: TaskServerRunnerCapabilitySnapshot): RemoteHost['serviceRole'] {
  if (snapshot.capabilities.some(capability => capability.key === 'integration-executor')) return 'integration';
  if (snapshot.capabilities.some(capability => capability.key === 'executor:review')) return 'review';
  if (snapshot.capabilities.some(capability => capability.key === 'executor:coding')) return 'coding';
  return /review/i.test(`${snapshot.runnerId} ${snapshot.name}`) ? 'review' : 'runner';
}

function mergeRecentTelemetry(
  existing: HostTelemetrySeries,
  recent: HostTelemetrySeries,
): HostTelemetrySeries {
  const points = new Map(
    [...existing.points, ...recent.points].map(point => [point.timestamp, point]),
  );
  const findings = new Map(
    [...existing.findings, ...recent.findings]
      .map(finding => [
        `${finding.kind}:${finding.isActive === false ? 'history' : 'active'}`,
        finding,
      ]),
  );
  return {
    ...existing,
    points: [...points.values()].sort((a, b) => a.timestamp.localeCompare(b.timestamp)),
    findings: [...findings.values()],
  };
}

function tryInjectHttpClient(): HttpClient | null {
  try {
    return inject(HttpClient, { optional: true });
  } catch {
    return null;
  }
}

function tryInjectProviderAuthStatus(): ProviderAuthStatusService | null {
  try {
    return inject(ProviderAuthStatusService, { optional: true });
  } catch {
    return null;
  }
}

function tryInjectNotificationService(): NotificationService | null {
  try {
    return inject(NotificationService, { optional: true });
  } catch {
    return null;
  }
}

function tryInjectAuthSession(): AuthSessionState | null {
  try {
    return inject(AuthSessionState, { optional: true });
  } catch {
    return null;
  }
}
