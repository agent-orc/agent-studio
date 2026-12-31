import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { RemoteHostsService, mergeReleaseReport } from './remote-hosts.service';
import { seedRemoteHosts } from './remote-hosts.seed';
import { AuthSessionState } from '../../../services/auth.service';
import type { RemoteHost } from '../models/remote-host.model';

function knownRunner(): RemoteHost {
  return {
    ...seedRemoteHosts(0)[0], id: 'agent-runner-01', clientId: 'agent-runner-01',
    name: 'agent-runner-01', role: 'remote', serviceRole: 'coding',
  };
}

it('does not seed local or historical runner machines for a networked installation', () => {
  expect(seedRemoteHosts(Date.now(), 'networked')).toEqual([]);
});

it('seeds only the intrinsic local machine for a local installation', () => {
  expect(seedRemoteHosts(Date.now(), 'local').map(host => host.id)).toEqual(['local']);
});

it('keeps a newer capability release report over an older drift snapshot', () => {
  const current = { ...seedRemoteHosts(0)[0], lastHeartbeatAt: '2026-10-16T08:00:00Z',
    release: { releaseId: 'current', version: '0.9.6' } };
  const merged = mergeReleaseReport(current, {
    runnerId: current.clientId, name: current.name, hostId: current.id, role: 'coding',
    release: { releaseId: 'old', version: '0.9.5' }, state: 'behind',
    behindByHours: 72, behindForHours: 72, alarmDue: true, reason: 'old report',
    lastSeenAt: '2026-10-13T08:00:00Z', heartbeatStale: true,
  });
  expect(merged.release?.version).toBe('0.9.6');
  expect(merged.releaseDrift).toBeNull();
});

function flushRunnerInfrastructureFailures(http: HttpTestingController): void {
  for (const request of http.match('/api/v1/management/runner-infrastructure-failures')) request.flush([]);
}

/** Side channels every reload fires. */
function flushHostHydration(http: HttpTestingController): void {
  for (const request of http.match('/api/v1/management/links')) request.flush([]);
  for (const request of http.match('/api/v1/management/host-releases')) {
    request.flush({ observedAt: '2026-09-15T12:00:00Z', stable: { version: '0.3.0' }, behindCount: 0, hosts: [] });
  }
  for (const request of http.match('/api/v1/management/provider-refusals?days=14')) request.flush([]);
  for (const request of http.match('/api/deploy/run-hosts')) request.flush([]);
}

describe('RemoteHostsService', () => {
  let svc: RemoteHostsService;

  beforeEach(() => {
    vi.useFakeTimers();
    svc = new RemoteHostsService();
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('seeds the registry on first load with only the local machine', () => {
    svc.ensureLoaded();
    const hosts = svc.hosts();
    expect(hosts.length).toBe(1);
    expect(hosts[0]).toMatchObject({
      id: 'local',
      name: 'Local machine',
      role: 'local',
      clientId: 'local-default',
    });
    expect(hosts.some((h) => h.role === 'local')).toBe(true);
    expect(hosts.some((h) => h.role === 'remote')).toBe(false);
    expect(svc.loading()).toBe(false);
    expect(svc.error()).toBeNull();
  });

  it('ensureLoaded revalidates live state on every mount', () => {
    const spy = vi.spyOn(svc, 'reload');
    svc.ensureLoaded();
    svc.ensureLoaded();
    expect(spy).toHaveBeenCalledTimes(2);
  });

  it('refresh initializes an empty registry before hydrating live data', () => {
    svc.refresh();

    expect(svc.hosts().length).toBeGreaterThan(0);
  });

  it('refreshes without replacing an already visible registry with a seed', () => {
    svc.ensureLoaded();
    const previousIds = svc.hosts().map(host => host.id);

    svc.refresh();

    expect(svc.hosts().map(host => host.id)).toEqual(previousIds);
  });

});

describe('RemoteHostsService client registry hydration', () => {
  function standaloneRegistry() {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    TestBed.inject(AuthSessionState).status.set({
      profile: 'networked', standaloneTaskServer: true, authenticated: true, bootstrapRequired: false,
    });
    const http = TestBed.inject(HttpTestingController);
    const service = TestBed.inject(RemoteHostsService);
    const runner = {
      runnerId: 'machine-coding', name: 'Coding', hostId: 'machine', instanceId: 'coding-instance',
      lastSeenAt: new Date().toISOString(), hostAdmission: { admissionState: 'open' }, capabilities: [],
    };
    const poll = () => {
      service.refresh();
      flushHostHydration(http);
      flushRunnerInfrastructureFailures(http);
      return http.expectOne('/api/v1/management/remote-hosts');
    };
    return { service, http, runner, poll };
  }

  it('keeps a recovered runner online when a stale poll arrives late', () => {
    const { service, runner, poll } = standaloneRegistry();
    const silent = { ...runner, lastSeenAt: new Date(Date.now() - 6 * 60_000).toISOString() };
    poll().flush([silent]);
    expect(service.hosts()[0].status).toBe('offline');
    const earlier = poll();
    poll().flush([runner]);
    expect(service.hosts()[0].status).toBe('online');
    earlier.flush([silent]);
    expect(service.hosts()[0].status).toBe('online');
  });

  it('returns a standalone role to online when a CLI update finishes and admission reopens', () => {
    const { service, runner, poll } = standaloneRegistry();
    poll().flush([{ ...runner, hostAdmission: { admissionState: 'operator-draining' },
      cliUpdate: { state: 'upgrading' } }]);
    expect(service.hosts()[0].status).toBe('draining');
    poll().flush([{ ...runner, cliUpdate: { state: 'succeeded' } }]);
    expect(service.hosts()[0]).toMatchObject({ status: 'online', cliUpdate: { state: 'succeeded' } });
  });

  it('keeps a confirmed CLI drain and cancellation over registry reads started before confirmation', () => {
    const { service, runner, http, poll } = standaloneRegistry();
    const other = { ...runner, runnerId: 'other-coding', hostId: 'other', instanceId: 'other-instance' };
    const draining = { ...runner, hostAdmission: { admissionState: 'operator-draining' },
      cliUpdate: { state: 'draining', canCancel: true } };
    const url = '/api/v1/management/remote-hosts/machine/cli-update';
    poll().flush([runner, other]);

    const beforeDrain = poll();
    service.updateClis(runner.runnerId);
    http.expectOne(url).flush(draining.cliUpdate);
    beforeDrain.flush([{ ...runner, cliUpdate: { state: 'succeeded' } }, { ...other, name: 'Updated' }]);
    expect(service.hosts()[0]).toMatchObject({ status: 'draining', cliUpdate: draining.cliUpdate });
    expect(service.hosts()[1].name).toBe('Updated');

    poll().flush([draining, other]);
    service.cancelCliUpdate(runner.runnerId);
    const beforeCancel = poll();
    const cancelled = { state: 'cancelled', canCancel: false };
    http.expectOne(url + '/cancel').flush(cancelled);
    beforeCancel.flush([draining, other]);
    expect(service.hosts()[0]).toMatchObject({ status: 'online', cliUpdate: cancelled });

    poll().flush([draining, other]);
    expect(service.hosts()[0]).toMatchObject({ status: 'draining', cliUpdate: draining.cliUpdate });
    http.verify();
  });

  it('serializes CLI actions across roles on one host and allows a retry after failure', () => {
    const { service, runner, http, poll } = standaloneRegistry();
    const review = { ...runner, runnerId: 'machine-review', instanceId: 'review-instance', name: 'Review' };
    const silent = { ...runner, runnerId: 'machine-offline', lastSeenAt: new Date(Date.now() - 6 * 60_000).toISOString() };
    poll().flush([runner, review, silent]);
    const url = '/api/v1/management/remote-hosts/machine/cli-update';
    service.updateClis(runner.runnerId);
    const pending = http.expectOne(url);
    service.updateClis(review.runnerId);
    http.expectNone(url);
    pending.flush(null, { status: 409, statusText: 'Conflict' });
    service.updateClis(review.runnerId);
    http.expectOne(url).flush({ state: 'draining', canCancel: true });
    expect(service.hosts().every(host => host.cliUpdate?.state === 'draining')).toBe(true);
    expect(service.hosts().map(host => host.status)).toEqual(['draining', 'draining', 'offline']);
    service.cancelCliUpdate(runner.runnerId);
    const cancel = http.expectOne(url + '/cancel');
    service.cancelCliUpdate(review.runnerId);
    http.expectNone(url + '/cancel');
    cancel.flush({ state: 'cancelled', canCancel: false });
    expect(service.hosts().every(host => host.cliUpdate?.state === 'cancelled')).toBe(true);
    expect(service.hosts().map(host => host.status)).toEqual(['online', 'online', 'offline']);
    http.verify();
  });

  it('displays a standalone coding role only after a registered instance reports', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    TestBed.inject(AuthSessionState).status.set({
      profile: 'networked', standaloneTaskServer: true, authenticated: true, bootstrapRequired: false,
    });
    const http = TestBed.inject(HttpTestingController);
    const service = TestBed.inject(RemoteHostsService);
    const coding = {
      runnerId: 'physical-a-coding', name: 'Coding', hostId: 'physical-a',
      instanceId: 'coding-instance', lastSeenAt: new Date().toISOString(),
      hostAdmission: { admissionState: 'open' }, capabilities: [{ key: 'executor:coding', isFresh: true,
        healthState: 'healthy', advertisedStatus: 'ready' }],
    };
    service.reload();
    http.expectNone('/api/clients');
    http.expectOne('/api/v1/management/remote-hosts').flush([{ ...coding, instanceId: null }]);
    expect(service.hosts().some(host => host.id === coding.runnerId)).toBe(false);

    service.refresh();
    http.expectOne('/api/v1/management/remote-hosts').flush([coding]);
    expect(service.hosts().find(host => host.id === coding.runnerId)).toMatchObject({
      status: 'online', serviceRole: 'coding', runnerInstanceId: coding.instanceId,
    });
  });

  it('uses capability hosts and ignores legacy client machines in the networked profile', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    TestBed.inject(AuthSessionState).status.set({
      profile: 'networked', authenticated: true, bootstrapRequired: false,
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);
    svc.reload();
    expect(svc.hosts()).toEqual([]);
    http.expectOne('/api/clients').flush([{
      id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service',
      registeredAt: '2026-08-05T14:35:00Z', lastSeenAt: null,
    }]);
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    expect(svc.hosts()).toEqual([]);
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });
  it('lists a run host in the networked profile from its last claim, not a heartbeat (F4)', () => {
    vi.useRealTimers();
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    TestBed.inject(AuthSessionState).status.set({
      profile: 'networked', authenticated: true, bootstrapRequired: false,
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);
    svc.reload();
    http.expectOne('/api/clients').flush([]);
    http.expectOne('/api/deploy/run-hosts').flush([{
      id: 'runner_deploy', name: 'run-host-1', state: 'reachable', projects: ['PROJ-002'],
      lastSeenAt: '2026-11-16T10:00:00Z', lastClaimAt: '2026-11-16T09:59:00Z', lastReportAt: '2026-11-16T10:00:00Z',
    }]);
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    expect(svc.hosts()).toEqual([expect.objectContaining({
      id: 'runner_deploy', name: 'run-host-1', serviceRole: 'deploy', status: 'online',
      lastClaimAt: '2026-11-16T09:59:00Z', lastReportAt: '2026-11-16T10:00:00Z',
    })]);
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('hydrates runner infrastructure failures for Execution Hosts', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);

    svc.reload();
    http.expectOne('/api/clients').flush([]);
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    http.expectOne('/api/v1/management/runner-infrastructure-failures').flush([{
      taskKey: 'AGT-2736', attempts: 3, fingerprint: '48c9f04a9955a23e',
      host: 'agent-runner-01', lastError: 'fatal: not a git repository',
    }]);

    expect(svc.runnerInfrastructureFailures()).toEqual([expect.objectContaining({
      taskKey: 'AGT-2736', attempts: 3, fingerprint: '48c9f04a9955a23e',
    })]);
    flushHostHydration(http);
    http.verify();
  });

  it('hydrates daily provider refusal counts for fleet visibility', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);

    svc.reload();
    http.expectOne('/api/clients').flush([]);
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    http.expectOne('/api/v1/management/links').flush([]);
    http.expectOne('/api/v1/management/host-releases').flush({
      observedAt: '2026-09-18T12:00:00Z', stable: null, behindCount: 0, hosts: [],
    });
    http.expectOne('/api/v1/management/provider-refusals?days=14').flush([{
      day: '2026-09-18',
      model: 'gpt-6-astra',
      count: 2,
      refusals: ['unsupported_parameter access_programs.cyber'],
    }]);

    expect(svc.providerRefusals()).toEqual([expect.objectContaining({
      model: 'gpt-6-astra',
      count: 2,
    })]);
    flushRunnerInfrastructureFailures(http);
    for (const request of http.match('/api/deploy/run-hosts')) request.flush([]);
    http.verify();
  });

  it('surfaces a corrupt identity and does not request telemetry for it', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);

    svc.reload();
    http.expectOne('/api/clients').flush([{
      id: 'agent-runner-01',
      displayName: 'agent-runner-01',
      emoji: null,
      colour: null,
      kind: 'service',
      registeredAt: '2026-08-05T14:35:00Z',
      lastSeenAt: null,
      tokenBudgetMonthly: null,
      notes: null,
      identityFileError: 'identity file corrupt: agent-runner-01.json',
      identityFileName: 'agent-runner-01.json',
      identityFileModifiedAt: '2026-08-05T14:35:00Z',
      identityRestoreHint: 'Restore a valid file or re-register with POST /api/clients/register.',
    }]);
    http.expectOne('/api/v1/management/remote-hosts').flush([]);

    expect(svc.identityDiagnostics()).toHaveLength(1);
    expect(svc.hosts().find(host => host.clientId === 'agent-runner-01')).toMatchObject({
      status: 'offline',
      identityFileError: 'identity file corrupt: agent-runner-01.json',
      telemetryLoading: false,
    });
    http.expectNone('/api/clients/agent-runner-01/telemetry?window=14d');
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('preserves a loaded 14-day series and replaces an updated active finding', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);
    const now = new Date();
    const older = new Date(now.getTime() - 60_000).toISOString();
    const latest = now.toISOString();
    const client = {
      id: 'agent-runner-01',
      displayName: 'agent-runner-01',
      kind: 'service',
      registeredAt: older,
      lastSeenAt: latest,
      runnerGitStatus: 'ready' as const,
    };
    const point = (timestamp: string, load1: number) => ({
      timestamp,
      cpuPercent: 40,
      load1,
      load5: load1,
      load15: load1,
      memoryUsedBytes: 4_000_000_000,
      memoryTotalBytes: 16_000_000_000,
      swapInBytesPerSecond: 0,
      swapOutBytesPerSecond: 0,
      cpuStealPercent: 0,
      ioWaitPercent: 0,
      cpuCores: 12,
      activeSlots: 1,
    });

    svc.reload();
    http.expectOne('/api/clients').flush([client]);
    http.expectOne('/api/clients/agent-runner-01/telemetry?window=14d').flush({
      clientId: client.id,
      window: '14d',
      points: [point(older, 2)],
      findings: [{
        kind: 'oversubscribed',
        label: 'Oversubscribed',
        since: older,
        until: older,
        occurrences: 1,
        isActive: true,
      }],
    });
    http.expectOne('/api/v1/management/remote-hosts').flush([]);

    svc.refresh();
    http.expectOne('/api/clients').flush([client]);
    http.expectOne('/api/clients/agent-runner-01/telemetry?window=1h').flush({
      clientId: client.id,
      window: '1h',
      points: [point(latest, 3)],
      findings: [{
        kind: 'oversubscribed',
        label: 'Oversubscribed',
        since: older,
        until: latest,
        occurrences: 1,
        isActive: true,
      }],
    });
    http.expectOne('/api/v1/management/remote-hosts').flush([]);

    expect(svc.hosts().find(host => host.id === client.id)?.telemetry).toMatchObject({
      window: '14d',
      points: [{ timestamp: older }, { timestamp: latest }],
      findings: [{ kind: 'oversubscribed', since: older, until: latest, isActive: true }],
    });
    expect(svc.hosts().find(host => host.id === client.id)?.telemetry?.findings).toHaveLength(1);
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('projects fresh and stale LastSeen and takes retirement only from the server', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);
    const now = Date.now();

    svc.reload();
    http.expectOne('/api/clients').flush([{
      id: 'agent-runner-01',
      displayName: 'agent-runner-01',
      emoji: null,
      colour: null,
      kind: 'agent-instance',
      registeredAt: new Date(now - 10_000).toISOString(),
      lastSeenAt: new Date(now - 30_000).toISOString(),
      tokenBudgetMonthly: null,
      notes: null,
      runnerGitStatus: 'read-only',
      runnerGitDetail: 'push-dry-run failed (128): permission denied',
      runnerActiveSlots: 1,
      runnerAvailableSlots: 19,
    }]);
    http.expectOne('/api/clients/agent-runner-01/telemetry?window=14d').flush({
      clientId: 'agent-runner-01', window: '14d', points: [], findings: [],
    });
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')).toMatchObject({
      status: 'online',
      lastHeartbeatAt: new Date(now - 30_000).toISOString(),
      gitPushStatus: 'read-only',
      gitPushDetail: 'push-dry-run failed (128): permission denied',
      activeTaskCount: 1,
      availableSlots: 19,
      liveDataState: 'ready',
    });

    svc.reload();
    http.expectOne('/api/clients').flush([{
      id: 'agent-runner-01',
      displayName: 'agent-runner-01',
      emoji: null,
      colour: null,
      kind: 'agent-instance',
      registeredAt: new Date(now - 300_000).toISOString(),
      lastSeenAt: new Date(now - 180_000).toISOString(),
      tokenBudgetMonthly: null,
      notes: null,
    }]);
    http.expectOne('/api/clients/agent-runner-01/telemetry?window=14d').flush({
      clientId: 'agent-runner-01', window: '14d', points: [], findings: [],
    });
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.status).toBe('degraded');

    svc.reload();
    http.expectOne('/api/clients').flush([{
      id: 'agent-runner-01', displayName: 'agent-runner-01', emoji: null, colour: null,
      kind: 'agent-instance', registeredAt: new Date(now - 900_000).toISOString(),
      lastSeenAt: new Date(now - 600_000).toISOString(), tokenBudgetMonthly: null, notes: null,
    }]);
    http.expectOne('/api/clients/agent-runner-01/telemetry?window=14d').flush({
      clientId: 'agent-runner-01', window: '14d', points: [], findings: [],
    });
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.status).toBe('offline');

    svc.reload();
    http.expectOne('/api/clients').flush([{
      id: 'agent-runner-01', displayName: 'agent-runner-01', emoji: null, colour: null,
      kind: 'retired', registeredAt: new Date(now).toISOString(),
      lastSeenAt: new Date(now).toISOString(), tokenBudgetMonthly: null, notes: null,
    }]);
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.status).toBe('retired');
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('projects the versioned workflow-push capability without closing task inflow', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);
    const now = new Date().toISOString();
    const capability = (key: string, advertisedStatus: string, detail: string | null) => ({
      key,
      category: 'source',
      advertisedStatus,
      healthState: 'healthy',
      reason: null,
      advertisedAt: now,
      freshUntil: new Date(Date.now() + 120_000).toISOString(),
      isFresh: true,
      firstFailureAt: null,
      lastFailureAt: null,
      cooldownUntil: null,
      canaryClaimId: null,
      consecutiveFailures: 0,
      version: 'available',
      identity: 'https://github.com/example/repo.git',
      detail,
      affectedClaims: [],
      recoveryHistory: [],
    });

    svc.reload();
    http.expectOne('/api/clients').flush([]);
    http.expectOne('/api/v1/management/remote-hosts').flush([{
      runnerId: 'agent-runner-01',
      name: 'agent-runner-01',
      hostId: 'runner-host',
      instanceId: 'runner-host:42',
      runnerVersion: '1.0.0',
      protocolVersion: 2,
      status: 'active',
      registeredAt: now,
      lastSeenAt: now,
      hostAdmission: {
        hostId: 'runner-host',
        admissionState: 'open',
        automaticDrainReason: null,
        automaticDrainAt: null,
        operatorDrainReason: null,
        operatorDrainAt: null,
      },
      capabilities: [
        capability('git:push', 'ready', 'contents ready'),
        capability('git:workflow-push', 'ready-no-workflow-scope', 'workflow scope missing'),
      ],
      telemetry: null,
    }]);

    expect(svc.hosts().find(host => host.id === 'agent-runner-01')).toMatchObject({
      gitPushStatus: 'ready-no-workflow-scope',
      gitPushDetail: 'workflow scope missing',
      releaseId: '1.0.0',
      runnerInstanceId: 'runner-host:42',
      runnerProtocolVersion: 2,
    });
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('ends a coding pause through the resume action and reads the open host back', () => {
    TestBed.configureTestingModule({ providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()] });
    const svc = TestBed.inject(RemoteHostsService);
    svc.hosts.set([seedRemoteHosts(0)[0], knownRunner()]);
    const http = TestBed.inject(HttpTestingController);
    const client = { id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service',
      registeredAt: new Date().toISOString(), lastSeenAt: null };
    const pause = { host: 'agent-runner-01', state: 'paused', reason: '3 different cards failed.',
      startedAt: '2026-12-27T11:20:00Z', endsAt: '2026-12-27T11:30:00Z', durationMinutes: 10, cards: [] };
    const runner = () => svc.hosts().find(host => host.id === 'agent-runner-01');
    svc.reload();
    http.expectOne('/api/clients').flush([{ ...client, codingPause: pause }]);
    expect(runner()?.codingPause).toEqual(pause);

    svc.resume('agent-runner-01');
    http.expectOne({ method: 'POST', url: '/api/clients/agent-runner-01/resume' }).flush(client);
    http.expectOne('/api/clients').flush([client]);
    expect(runner()?.codingPause).toBeNull();
  });

  it('persists drain through the lifecycle API before reloading', () => {
    TestBed.configureTestingModule({ providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()] });
    const svc = TestBed.inject(RemoteHostsService);
    svc.hosts.set([seedRemoteHosts(0)[0], knownRunner()]);
    const http = TestBed.inject(HttpTestingController);
    svc.reload();
    http.expectOne('/api/clients').flush([]);
    http.expectOne('/api/v1/management/remote-hosts').flush([]);

    svc.drain('agent-runner-01');
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.busyAction).toBe('drain');
    http.expectOne('/api/clients/agent-runner-01/drain').flush({ id: 'agent-runner-01' });
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.busyAction).toBeNull();
    http.expectOne('/api/clients').flush([{ id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service', registeredAt: new Date().toISOString(), lastSeenAt: null, drainRequestedAt: new Date().toISOString() }]);
    http.expectOne('/api/clients/agent-runner-01/telemetry?window=14d').flush({ clientId: 'agent-runner-01', window: '14d', points: [], findings: [] });
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.status).toBe('draining');
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('projects live slot occupancy and role-local capacity from the Task Server snapshot', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);
    const now = new Date().toISOString();

    svc.reload();
    http.expectOne('/api/clients').flush([]);
    http.expectOne('/api/v1/management/remote-hosts').flush([{
      runnerId: 'agent-runner-01',
      name: 'agent-runner-01',
      hostId: 'runner-host',
      instanceId: 'runner-host:42',
      runnerVersion: '1.0.0',
      protocolVersion: 3,
      status: 'active',
      registeredAt: now,
      lastSeenAt: now,
      hostAdmission: { hostId: 'runner-host', admissionState: 'open' },
      capabilities: [{
        key: 'executor:coding', category: 'executor', advertisedStatus: 'ready',
        healthState: 'healthy', advertisedAt: now, freshUntil: now, isFresh: true,
        consecutiveFailures: 0, affectedClaims: [], recoveryHistory: [],
      }],
      telemetry: {
        observedAt: now,
        cpuPercent: 40,
        memoryUsedBytes: 4_000_000_000,
        memoryTotalBytes: 16_000_000_000,
        cpuCores: 8,
        activeSlots: 6,
      },
      roleMaxParallelism: 8,
      restartedAt: now,
      reviewsLost: 2,
      reviewRestarts: [{ restartedAt: now, hostId: 'agent-runner-01', instanceId: 'i-2', reviewsLost: 2,
        lostAttempts: [{ attemptId: 'review_a', taskKey: 'AGT-1', status: 'worker-not-reported' }] }],
    }]);

    expect(svc.hosts().find(host => host.id === 'agent-runner-01')).toMatchObject({
      activeTaskCount: 6,
      roleMaxParallelism: 8,
      serviceRole: 'coding',
      restartedAt: now,
      reviewsLost: 2,
      reviewRestarts: [{ restartedAt: now, hostId: 'agent-runner-01', instanceId: 'i-2', reviewsLost: 2,
        lostAttempts: [{ attemptId: 'review_a', taskKey: 'AGT-1', status: 'worker-not-reported' }] }],
    });
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('hydrates and updates the Task Server runtime capacity by host id and version', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);
    const now = new Date().toISOString();
    const capacity = {
      hostId: 'host-a',
      maxParallelism: 4,
      targetLoadPercent: 80,
      rampStrategy: 'balanced' as const,
      version: 1,
      updatedAt: now,
    };

    svc.reload();
    http.expectOne('/api/clients').flush([]);
    http.expectOne('/api/v1/management/remote-hosts').flush([{
      runnerId: 'agent-runner-01',
      name: 'agent-runner-01',
      hostId: 'host-a',
      instanceId: 'host-a:1',
      runnerVersion: '1.0.0',
      protocolVersion: 3,
      status: 'active',
      registeredAt: now,
      lastSeenAt: now,
      hostAdmission: {
        hostId: 'host-a',
        admissionState: 'open',
        automaticDrainReason: null,
        automaticDrainAt: null,
        operatorDrainReason: null,
        operatorDrainAt: null,
      },
      capabilities: [],
      telemetry: null,
      runtimeCapacity: capacity,
      effectiveMaxParallelism: 4,
      runtimeCapacityAppliedAt: now,
      runtimeCapacityAppliedVersion: 1,
      projectPolicy: {
        hostId: 'host-a',
        allowAllProjects: false,
        allowedProjectIds: ['PROJ-001'],
        version: 2,
        updatedAt: now,
      },
    }]);

    svc.setCapacity('agent-runner-01', 6, 85, 'aggressive');
    const request = http.expectOne('/api/v1/hosts/host-a/runtime-capacity');
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({
      maxParallelism: 6,
      targetLoadPercent: 85,
      rampStrategy: 'aggressive',
      expectedVersion: 1,
    });
    request.flush({
      ...capacity,
      maxParallelism: 6,
      targetLoadPercent: 85,
      rampStrategy: 'aggressive',
      version: 2,
    });

    expect(svc.hosts().find(host => host.id === 'agent-runner-01')).toMatchObject({
      runtimeCapacity: {
        maxParallelism: 6,
        targetLoadPercent: 85,
        rampStrategy: 'aggressive',
        version: 2,
      },
      effectiveMaxParallelism: 4,
      busyAction: null,
    });

    svc.setProjectPolicy('agent-runner-01', false, ['PROJ-002'], 2);
    const projectPolicyRequest = http.expectOne('/api/v1/hosts/host-a/project-policy');
    expect(projectPolicyRequest.request.method).toBe('PUT');
    expect(projectPolicyRequest.request.body).toEqual({
      allowAllProjects: false,
      allowedProjectIds: ['PROJ-002'],
      expectedVersion: 2,
    });
    projectPolicyRequest.flush({
      hostId: 'host-a',
      allowAllProjects: false,
      allowedProjectIds: ['PROJ-002'],
      version: 3,
      updatedAt: now,
    });
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.projectPolicy)
      .toMatchObject({ version: 3, allowedProjectIds: ['PROJ-002'] });
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('hydrates and updates monolith host capacity through the client identity', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);
    const now = new Date().toISOString();
    const client = {
      id: 'agent-runner-01',
      displayName: 'agent-runner-01',
      kind: 'service',
      registeredAt: now,
      lastSeenAt: now,
      runnerActiveSlots: 2,
      runnerAvailableSlots: 2,
      runnerDesiredMaxParallelism: 4,
      runnerTargetLoadPercent: 80,
      runnerRampStrategy: 'balanced',
      runnerEffectiveMaxParallelism: 4,
      runnerEffectiveMaxParallelismAppliedAt: now,
    };

    svc.reload();
    http.expectOne('/api/clients').flush([client]);
    http.expectOne('/api/clients/agent-runner-01/telemetry?window=14d').flush({
      clientId: 'agent-runner-01', window: '14d', points: [], findings: [],
    });
    // No Task Server record: the client identity is the capacity owner, marked
    // by version 0 so the write goes to the monolith route.
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')).toMatchObject({
      runtimeCapacity: {
        maxParallelism: 4,
        targetLoadPercent: 80,
        rampStrategy: 'balanced',
        version: 0,
      },
      effectiveMaxParallelism: 4,
    });

    svc.setCapacity('agent-runner-01', 6, 85, 'conservative');
    const request = http.expectOne('/api/clients/agent-runner-01/runner-capacity');
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({
      maxParallelism: 6,
      targetLoadPercent: 85,
      rampStrategy: 'conservative',
    });
    request.flush({
      ...client,
      runnerDesiredMaxParallelism: 6,
      runnerTargetLoadPercent: 85,
      runnerRampStrategy: 'conservative',
      runnerAvailableSlots: 4,
    });

    expect(svc.hosts().find(host => host.id === 'agent-runner-01')).toMatchObject({
      runtimeCapacity: {
        maxParallelism: 6,
        targetLoadPercent: 85,
        rampStrategy: 'conservative',
        version: 0,
      },
      availableSlots: 4,
      busyAction: null,
    });
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('never lets the client poll demote a Task Server capacity record', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);
    const now = new Date().toISOString();
    const client = {
      id: 'agent-runner-01',
      displayName: 'agent-runner-01',
      kind: 'service',
      registeredAt: now,
      lastSeenAt: now,
      // The monolith identity carries a stale migration seed of its own.
      runnerDesiredMaxParallelism: 2,
      runnerTargetLoadPercent: 80,
      runnerRampStrategy: 'balanced',
      runnerEffectiveMaxParallelism: 5,
      runnerEffectiveMaxParallelismAppliedAt: now,
    };
    const snapshot = {
      runnerId: 'agent-runner-01',
      name: 'agent-runner-01',
      hostId: 'host-a',
      instanceId: 'host-a:1',
      runnerVersion: '1.0.0',
      protocolVersion: 3,
      status: 'active',
      registeredAt: now,
      lastSeenAt: now,
      hostAdmission: {
        hostId: 'host-a',
        admissionState: 'open',
        automaticDrainReason: null,
        automaticDrainAt: null,
        operatorDrainReason: null,
        operatorDrainAt: null,
      },
      capabilities: [],
      telemetry: null,
      runtimeCapacity: {
        hostId: 'host-a',
        maxParallelism: 6,
        targetLoadPercent: 85,
        rampStrategy: 'conservative' as const,
        version: 3,
        updatedAt: now,
      },
      effectiveMaxParallelism: 6,
      runtimeCapacityAppliedAt: now,
      runtimeCapacityAppliedVersion: 3,
    };

    svc.reload();
    http.expectOne('/api/clients').flush([client]);
    http.expectOne('/api/clients/agent-runner-01/telemetry?window=14d').flush({
      clientId: 'agent-runner-01', window: '14d', points: [], findings: [],
    });
    http.expectOne('/api/v1/management/remote-hosts').flush([snapshot]);

    // Second poll: the client identity answers again, and must not overwrite the
    // versioned record with its own version-0 projection.
    svc.reload();
    http.expectOne('/api/clients').flush([client]);
    http.expectOne('/api/clients/agent-runner-01/telemetry?window=14d').flush({
      clientId: 'agent-runner-01', window: '14d', points: [], findings: [],
    });
    http.expectOne('/api/v1/management/remote-hosts').flush([{
      ...snapshot,
      effectiveMaxParallelism: null,
      runtimeCapacityAppliedAt: null,
      runtimeCapacityAppliedVersion: null,
    }]);

    expect(svc.hosts().find(host => host.id === 'agent-runner-01')).toMatchObject({
      runtimeCapacity: { maxParallelism: 6, rampStrategy: 'conservative', version: 3 },
      effectiveMaxParallelism: null,
      runtimeCapacityAppliedAt: null,
      runtimeCapacityAppliedVersion: null,
    });

    // And the write still goes to the versioned Task Server route.
    svc.setCapacity('agent-runner-01', 7, 85, 'conservative');
    const request = http.expectOne('/api/v1/hosts/host-a/runtime-capacity');
    expect(request.request.body).toMatchObject({ expectedVersion: 3 });
    request.flush({ ...snapshot.runtimeCapacity, maxParallelism: 7, version: 4 });
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('publishes a first ceiling for a host that has none through the client route', () => {
    TestBed.configureTestingModule({
      providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()],
    });
    const svc = TestBed.inject(RemoteHostsService);
    const http = TestBed.inject(HttpTestingController);
    const now = new Date().toISOString();
    const client = {
      id: 'agent-runner-01',
      displayName: 'agent-runner-01',
      kind: 'service',
      registeredAt: now,
      lastSeenAt: now,
      runnerActiveSlots: 1,
    };

    svc.reload();
    http.expectOne('/api/clients').flush([client]);
    http.expectOne('/api/clients/agent-runner-01/telemetry?window=14d').flush({
      clientId: 'agent-runner-01', window: '14d', points: [], findings: [],
    });
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    // Nobody ever declared a capacity: the row shows none, and that must stay a
    // starting point rather than blocking the write.
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.runtimeCapacity ?? null)
      .toBeNull();

    svc.setCapacity('agent-runner-01', 4, 80, 'balanced');
    const request = http.expectOne('/api/clients/agent-runner-01/runner-capacity');
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({
      maxParallelism: 4,
      targetLoadPercent: 80,
      rampStrategy: 'balanced',
    });
    request.flush({
      ...client,
      runnerDesiredMaxParallelism: 4,
      runnerTargetLoadPercent: 80,
      runnerRampStrategy: 'balanced',
      runnerAvailableSlots: 3,
    });

    expect(svc.hosts().find(host => host.id === 'agent-runner-01')).toMatchObject({
      runtimeCapacity: { maxParallelism: 4, targetLoadPercent: 80, version: 0 },
      availableSlots: 3,
      busyAction: null,
    });
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  /**
   * AGT-2826: the server owns the comparison, so the page adopts its verdict
   * verbatim and never re-derives one from the release label.
   */
  it('adopts the server release-drift verdict and the Stable reference', () => {
    TestBed.configureTestingModule({ providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()] });
    const svc = TestBed.inject(RemoteHostsService);
    svc.hosts.set([seedRemoteHosts(0)[0], knownRunner()]);
    const http = TestBed.inject(HttpTestingController);
    svc.reload();
    http.expectOne('/api/clients').flush([]);
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    for (const request of http.match('/api/v1/management/links')) request.flush([]);
    http.expectOne('/api/v1/management/provider-refusals?days=14').flush([]);

    http.expectOne('/api/v1/management/host-releases').flush({
      observedAt: '2026-09-15T12:00:00Z',
      stable: { version: '0.3.0', commit: 'aaaaaaa1111', builtAt: '2026-09-11T08:00:00Z' },
      behindCount: 1,
      hosts: [{
        runnerId: 'agent-runner-01',
        name: 'agent-runner-01',
        hostId: 'agent-runner-01',
        role: 'coding',
        release: {
          releaseId: 'agt-host-20260823T060000Z-bbbbbbb',
          version: '0.2.7',
          commit: 'bbbbbbb2222',
          builtAt: '2026-08-23T06:00:00Z',
        },
        state: 'behind',
        behindByHours: 458,
        behindForHours: 458,
        alarmDue: true,
        reason: 'The host build is 19d 2h older than the Stable build.',
        lastSeenAt: '2026-09-15T11:59:00Z',
        heartbeatStale: false,
      }],
    });

    expect(svc.stableRelease()?.version).toBe('0.3.0');
    const host = svc.hosts().find(item => item.clientId === 'agent-runner-01');
    expect(host?.release?.version).toBe('0.2.7');
    expect(host?.releaseDrift?.state).toBe('behind');
    expect(host?.releaseDrift?.alarmDue).toBe(true);
    // A host the server did not report must not inherit a stale verdict.
    expect(svc.hosts().find(item => item.clientId !== 'agent-runner-01')?.releaseDrift).toBeNull();
    flushRunnerInfrastructureFailures(http);
    for (const request of http.match('/api/deploy/run-hosts')) request.flush([]);
    http.verify();
  });

  it.each(['drift-first', 'capability-first'])(
    'keeps a newer capability release free of an older drift when %s settles first', order => {
      TestBed.configureTestingModule({ providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()] });
      const svc = TestBed.inject(RemoteHostsService);
      const http = TestBed.inject(HttpTestingController);
      const older = '2026-10-16T08:00:00Z';
      const newer = '2026-10-16T08:01:00Z';
      const oldRelease = { releaseId: 'old-build', version: '0.2.7', commit: 'old-commit' };
      const newRelease = { releaseId: 'new-build', version: '0.3.0', commit: 'new-commit' };
      const capability = [{
        runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'host-1', instanceId: 'host-1:1',
        runnerVersion: '0.3.0', protocolVersion: 3, status: 'active', registeredAt: older,
        lastSeenAt: newer, hostAdmission: { hostId: 'host-1', admissionState: 'open' },
        capabilities: [], release: newRelease,
      }];
      const drift = {
        observedAt: older, stable: { version: '0.3.0' }, behindCount: 1,
        hosts: [{
          runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'host-1', role: 'coding',
          release: oldRelease, state: 'behind', behindByHours: 100, behindForHours: 100,
          alarmDue: true, reason: 'Old build', lastSeenAt: older, heartbeatStale: false,
        }],
      };

      svc.reload();
      http.expectOne('/api/clients').flush([]);
      const capabilityRequest = http.expectOne('/api/v1/management/remote-hosts');
      const driftRequest = http.expectOne('/api/v1/management/host-releases');
      if (order === 'drift-first') {
        driftRequest.flush(drift);
        capabilityRequest.flush(capability);
      } else {
        capabilityRequest.flush(capability);
        driftRequest.flush(drift);
      }

      const host = svc.hosts().find(item => item.clientId === 'agent-runner-01');
      expect(host?.release).toEqual(newRelease);
      expect(host?.releaseDrift).toBeNull();
      flushHostHydration(http);
      flushRunnerInfrastructureFailures(http);
      http.verify();
    },
  );

  it.each(['drift-first', 'capability-first'])(
    'retains the drift verdict for the same release after a newer heartbeat when %s settles first', order => {
      TestBed.configureTestingModule({ providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()] });
      const svc = TestBed.inject(RemoteHostsService);
      svc.hosts.set([seedRemoteHosts(0)[0], knownRunner()]);
      const http = TestBed.inject(HttpTestingController);
      const older = '2026-10-16T08:00:00Z';
      const newer = '2026-10-16T08:01:00Z';
      const release = { releaseId: 'behind-build', version: '0.2.7', commit: 'behind-commit' };
      const capability = [{
        runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'host-1', instanceId: 'host-1:1',
        runnerVersion: '0.2.7', protocolVersion: 3, status: 'active', registeredAt: older,
        lastSeenAt: newer, hostAdmission: { hostId: 'host-1', admissionState: 'open' },
        capabilities: [], release,
      }];
      const verdict = {
        runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'host-1', role: 'coding',
        release, state: 'behind', behindByHours: 100, behindForHours: 100,
        alarmDue: true, reason: 'Behind Stable', lastSeenAt: older, heartbeatStale: false,
      };

      svc.reload();
      http.expectOne('/api/clients').flush([]);
      const capabilityRequest = http.expectOne('/api/v1/management/remote-hosts');
      const driftRequest = http.expectOne('/api/v1/management/host-releases');
      const drift = { observedAt: older, stable: { version: '0.3.0' }, behindCount: 1, hosts: [verdict] };
      if (order === 'drift-first') {
        driftRequest.flush(drift);
        capabilityRequest.flush(capability);
      } else {
        capabilityRequest.flush(capability);
        driftRequest.flush(drift);
      }

      const host = svc.hosts().find(item => item.clientId === 'agent-runner-01');
      expect(host?.release).toEqual(release);
      expect(host?.releaseDrift).toEqual(verdict);
      flushHostHydration(http);
      flushRunnerInfrastructureFailures(http);
      http.verify();
    },
  );

  it.each(['drift-first', 'capability-first'])(
    'clears the previous release and drift when a newer runner reports no release (%s)', order => {
      TestBed.configureTestingModule({ providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()] });
      const svc = TestBed.inject(RemoteHostsService);
      const http = TestBed.inject(HttpTestingController);
      const older = '2026-10-16T08:00:00Z';
      const newer = '2026-10-16T08:01:00Z';
      const oldRelease = { releaseId: 'old-build', version: '0.2.7', commit: 'old-commit' };

      svc.reload();
      http.expectOne('/api/clients').flush([]);
      const capabilityRequest = http.expectOne('/api/v1/management/remote-hosts');
      const driftRequest = http.expectOne('/api/v1/management/host-releases');
      const drift = {
        observedAt: older, stable: { version: '0.3.0' }, behindCount: 1,
        hosts: [{
          runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'host-1', role: 'coding',
          release: oldRelease, state: 'behind', behindByHours: 100, behindForHours: 100,
          alarmDue: true, reason: 'Old build', lastSeenAt: older, heartbeatStale: false,
        }],
      };
      const capability = [{
        runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'host-1', instanceId: 'host-1:2',
        runnerVersion: '0.3.0', protocolVersion: 3, status: 'active', registeredAt: older,
        lastSeenAt: newer, hostAdmission: { hostId: 'host-1', admissionState: 'open' },
        capabilities: [], release: null,
      }];
      if (order === 'drift-first') {
        driftRequest.flush(drift);
        capabilityRequest.flush(capability);
      } else {
        capabilityRequest.flush(capability);
        driftRequest.flush(drift);
      }

      const host = svc.hosts().find(item => item.clientId === 'agent-runner-01');
      expect(host?.release).toBeNull();
      expect(host?.releaseDrift).toBeNull();
      flushHostHydration(http);
      flushRunnerInfrastructureFailures(http);
      http.verify();
    },
  );

  it('invalidates cached project proofs before reloading a re-probed host', () => {
    TestBed.configureTestingModule({ providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()] });
    const svc = TestBed.inject(RemoteHostsService);
    svc.hosts.set([seedRemoteHosts(0)[0], knownRunner()]);
    const http = TestBed.inject(HttpTestingController);
    svc.reload();
    http.expectOne('/api/clients').flush([]);
    http.expectOne('/api/v1/management/remote-hosts').flush([]);

    svc.reprobe('agent-runner-01');
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.busyAction).toBe('reprobe');
    http.expectOne('/api/clients/agent-runner-01/runner-project-preflights/invalidate').flush({ id: 'agent-runner-01' });
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.busyAction).toBeNull();
    http.expectOne('/api/clients').flush([]);
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.busyAction).toBeNull();

    svc.reprobe('agent-runner-01');
    http.expectOne('/api/clients/agent-runner-01/runner-project-preflights/invalidate').flush({ id: 'agent-runner-01' });
    http.expectOne('/api/clients').flush([]);
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    flushHostHydration(http);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('frees the role after an accepted capability re-probe so another key can be re-probed', () => {
    TestBed.configureTestingModule({ providers: [RemoteHostsService, provideHttpClient(), provideHttpClientTesting()] });
    const svc = TestBed.inject(RemoteHostsService);
    svc.hosts.set([seedRemoteHosts(0)[0], knownRunner()]);
    const http = TestBed.inject(HttpTestingController);
    const url = '/api/v1/management/remote-hosts/agent-runner-01/capabilities/reprobe';
    const flushReload = () => {
      http.expectOne('/api/clients').flush([]);
      http.expectOne('/api/v1/management/remote-hosts').flush([]);
      flushHostHydration(http);
      flushRunnerInfrastructureFailures(http);
    };
    svc.reload();
    flushReload();

    svc.reprobeCapability('agent-runner-01', 'git');
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.busyAction).toBe('reprobe');
    const first = http.expectOne(url);
    expect(first.request.body).toEqual({ capability: 'git' });
    first.flush(null, { status: 202, statusText: 'Accepted' });
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.busyAction).toBeNull();
    flushReload();
    expect(svc.hosts().find(host => host.id === 'agent-runner-01')?.busyAction).toBeNull();

    svc.reprobeCapability('agent-runner-01', 'node');
    expect(http.expectOne(url).request.body).toEqual({ capability: 'node' });
    http.verify();
  });
});
