import { describe, expect, it } from 'vitest';
import type { TaskInfo } from '../../../models/task.model';
import {
  providerAuthBadgesForSnapshot,
  providerAuthBadgesForHost,
  providerAuthWaitReason,
  modelCliVersionWaitReason,
} from './provider-auth.model';
import type { RemoteHost, TaskServerRunnerCapabilitySnapshot } from './remote-host.model';

const NOW = Date.parse('2026-08-04T12:00:00Z');
const UP_LINK = {
  runnerId: 'agent-runner-01', kind: 'ssh-reverse' as const, state: 'up' as const,
  since: '2026-08-04T11:53:00Z', lastHeartbeatAt: '2026-08-04T11:59:50Z',
  lastProbe: null, lastError: null, attempt: 0, nextRetryAt: null,
  childPid: 123, notificationRaisedAt: null,
};

describe('provider auth projection', () => {
  it('shows only fresh accepted models from each host credential probe', () => {
    const host = snapshot('ready', 'healthy', true, undefined, null, 'ok', null, 'codex');
    const baseline = host.capabilities[0];
    host.capabilities.push(
      { ...baseline, key: 'model-acceptance:codex:gpt-6-luna', category: 'model-acceptance', advertisedStatus: 'ready' },
      { ...baseline, key: 'model-acceptance:codex:gpt-6-sol', category: 'model-acceptance', advertisedStatus: 'unavailable' },
    );
    expect(providerAuthBadgesForSnapshot(host, NOW)[0].acceptedModels).toEqual(['gpt-6-luna']);
    const executionHost = {
      id: 'host-berlin', name: 'runner-berlin', status: 'online',
      lastHeartbeatAt: '2026-08-04T11:59:50Z', capabilityHealth: host.capabilities,
    } as unknown as RemoteHost;
    expect(providerAuthBadgesForHost(executionHost, NOW)[0].acceptedModels).toEqual(['gpt-6-luna']);
  });
  it('lists each unproven model with the probe reason the host advertised', () => {
    const host = snapshot('ready', 'healthy', true, undefined, null, 'ok', null, 'claude');
    const baseline = host.capabilities[0];
    host.capabilities.push(
      { ...baseline, key: 'model-acceptance:claude:claude-opus-5-5', category: 'model-acceptance', advertisedStatus: 'ready' },
      {
        ...baseline, key: 'model-acceptance:claude:claude-sonnet-5-5', category: 'model-acceptance',
        advertisedStatus: 'unavailable', detail: 'Refused by provider: not available for your account.',
      },
      { ...baseline, key: 'model-acceptance:claude:claude-haiku-5-5', category: 'model-acceptance', advertisedStatus: 'unknown', detail: null },
    );
    const executionHost = {
      id: 'host-berlin', name: 'runner-berlin', status: 'online',
      lastHeartbeatAt: '2026-08-04T11:59:50Z', capabilityHealth: host.capabilities,
    } as unknown as RemoteHost;
    for (const badge of [providerAuthBadgesForSnapshot(host, NOW)[0], providerAuthBadgesForHost(executionHost, NOW)[0]]) {
      expect(badge.unprovenModels).toEqual([
        { model: 'claude-haiku-5-5', status: 'unknown', detail: 'The host gave no reason.' },
        { model: 'claude-sonnet-5-5', status: 'unavailable', detail: 'Refused by provider: not available for your account.' },
      ]);
    }
  });
  it('shows the model CLI minimum as the Ready-card wait reason', () => {
    const task = {
      state: '2-ready', cliType: 'codex', model: 'gpt-6-astra',
      executionLocation: { configuredRunnerId: 'host-berlin' },
    } as TaskInfo;
    const host = snapshot('ready', 'healthy', true);
    host.installedClis = [{
      name: 'codex', version: '0.144.1', installPath: '/usr/local/bin/codex',
      checkedAt: '2026-08-04T11:59:30Z', targetVersion: '0.154.0', isBelowTarget: true,
    }];

    expect(modelCliVersionWaitReason(task, [host])?.label)
      .toBe('Needs codex-cli ≥ 0.153 (host has 0.144.1)');
  });
  it('maps fresh probe truth to OK, unavailable, and unknown badges with detail', () => {
    const ok = providerAuthBadgesForSnapshot(snapshot('ready', 'healthy', true), NOW)[0];
    const unavailable = providerAuthBadgesForSnapshot(
      snapshot('unavailable', 'healthy', true, 'Not logged in', null, 'signed-out'),
      NOW,
    )[0];
    const unknown = providerAuthBadgesForSnapshot(snapshot('ready', 'healthy', false), NOW)[0];

    expect(ok.state).toBe('ok');
    expect(unavailable.state).toBe('unavailable');
    expect(unavailable.detail).toContain('Not logged in');
    expect(unknown.state).toBe('unknown');
    expect(unknown.detail).toContain('expired');
  });

  it('warns fourteen days before a known credential expiry', () => {
    const expiresAt = new Date(NOW + 13 * 24 * 60 * 60_000).toISOString();
    const badge = providerAuthBadgesForSnapshot(
      snapshot('ready', 'healthy', true, undefined, expiresAt),
      NOW,
    )[0];

    expect(badge.expiresSoon).toBe(true);
    expect(badge.state).toBe('expiring');
    expect(badge.expiryLabel).toBe('Expires in 13 days');
  });

  it('distinguishes transient retry, provider limit, and genuine sign-out', () => {
    const retrying = providerAuthBadgesForSnapshot(
      snapshot('ready', 'healthy', true, 'refresh race', null, 'transient-auth-error'),
      NOW,
    )[0];
    const limitedUntil = '2026-08-04T12:15:00Z';
    const limited = providerAuthBadgesForSnapshot(
      snapshot('limited', 'healthy', true, 'rate limited', null, 'rate-limited', limitedUntil),
      NOW,
    )[0];
    const signedOut = providerAuthBadgesForSnapshot(
      snapshot('unavailable', 'healthy', true, 'Not logged in', null, 'signed-out'),
      NOW,
    )[0];

    expect(retrying.state).toBe('retrying');
    expect(limited.state).toBe('limited');
    expect(limited.limitedUntil).toBe(limitedUntil);
    expect(signedOut.state).toBe('unavailable');
  });

  it('shows a negotiated incident as a retry without offering sign-in', () => {
    const task = {
      state: '2-ready', cliType: 'codex',
      executionLocation: { configuredRunnerId: 'agent-runner-01' },
    } as TaskInfo;
    const incident = snapshot('unavailable', 'draining', true,
      'Applicable provider incident; retry scheduled', null, 'signed-out', null, 'codex');
    incident.capabilities[1] = {
      ...incident.capabilities[1], signal: 'provider_incident', healthOutcome: 'provider_incident',
      credentialHealth: 'unknown', serviceAvailability: 'unavailable',
    };
    const badge = providerAuthBadgesForSnapshot(incident, NOW);
    const wait = providerAuthWaitReason(task, badge, [UP_LINK]);
    expect(badge[0].state).toBe('retrying');
    expect(wait?.label).toContain('provider incident');
    expect(wait?.signInTarget).toBeNull();
    expect(wait?.claudeSignInTarget).toBeNull();

    incident.capabilities[1] = {
      ...incident.capabilities[1], signal: 'credential_invalid', healthOutcome: 'credential_invalid',
      credentialHealth: 'invalid', serviceAvailability: 'unknown', consecutiveFailures: 0,
    };
    const invalid = providerAuthWaitReason(task, providerAuthBadgesForSnapshot(incident, NOW), [UP_LINK]);
    expect(invalid?.signInTarget?.runnerId).toBe('agent-runner-01');
  });

  it('holds a Ready card on its configured host until usable auth is advertised', () => {
    const task = {
      state: '2-ready',
      cliType: 'claude',
      executionLocation: {
        state: 'queued-remote',
        executionKind: 'remote',
        runnerId: 'agent-runner-01',
        configuredRunnerId: 'agent-runner-01',
        connectionState: 'queued',
        leaseState: 'none',
        trustReason: 'fixture',
      },
    } as TaskInfo;
    const unavailable = providerAuthBadgesForSnapshot(
      snapshot('unavailable', 'healthy', true, 'Not logged in', null, 'signed-out'),
      NOW,
    );

    expect(providerAuthWaitReason(task, unavailable, [UP_LINK])).toMatchObject({
      label: 'Waiting for Claude sign-in on runner-berlin',
      hostNames: ['runner-berlin'],
    });
    expect(providerAuthWaitReason(task, providerAuthBadgesForSnapshot(snapshot('ready', 'healthy', true), NOW)))
      .toBeNull();
    expect(providerAuthWaitReason({ ...task, state: '3-progress' }, unavailable)).toBeNull();
  });

  it('holds an unassigned Ready card when no reachable runner has usable auth', () => {
    const task = {
      state: '2-ready',
      cliType: 'claude',
    } as TaskInfo;
    const unavailable = providerAuthBadgesForSnapshot(
      snapshot('unavailable', 'healthy', true, 'Not logged in', null, 'signed-out'),
      NOW,
    );

    expect(providerAuthWaitReason(task, unavailable)).toMatchObject({
      label: 'Waiting for Claude sign-in on runner-berlin',
    });
    expect(providerAuthWaitReason(task, providerAuthBadgesForSnapshot(
      snapshot('ready', 'healthy', true),
      NOW,
    ))).toBeNull();

    expect(providerAuthWaitReason(task, providerAuthBadgesForSnapshot(
      snapshot('ready', 'healthy', true, 'refresh race', null, 'transient-auth-error'),
      NOW,
    ))).toBeNull();

    const limited = providerAuthWaitReason(task, providerAuthBadgesForSnapshot(
      snapshot(
        'limited',
        'healthy',
        true,
        'rate limited',
        null,
        'rate-limited',
        '2026-08-04T12:15:00Z',
      ),
      NOW,
    ));
    expect(limited?.label).toContain('Claude rate-limited');
    expect(limited?.label).not.toContain('sign-in');
  });

  it('uses runner link loss for an unknown badge and reserves sign-in for two logout probes', () => {
    const task = {
      state: '2-ready', cliType: 'claude',
      executionLocation: {
        state: 'queued-remote', executionKind: 'remote', runnerId: 'agent-runner-01',
        configuredRunnerId: 'agent-runner-01', connectionState: 'queued', leaseState: 'none', trustReason: 'fixture',
      },
    } as TaskInfo;
    const stale = providerAuthBadgesForSnapshot(snapshot('ready', 'healthy', false), NOW);

    const unreachable = providerAuthWaitReason(task, stale);
    expect(unreachable?.label).toBe(
      'runner-berlin unreachable since 2026-08-04T11:59:50Z (no runner heartbeat; Task Server link or runner service down)',
    );
    expect(unreachable?.label).not.toContain('sign-in');

    const supervised = providerAuthWaitReason(task, stale, [{
      runnerId: 'agent-runner-01', kind: 'ssh-reverse', state: 'reconnecting',
      since: '2026-08-04T11:53:00Z', lastHeartbeatAt: '2026-08-04T11:52:00Z',
      lastProbe: null, lastError: 'route failed', attempt: 7, nextRetryAt: null,
      childPid: null, notificationRaisedAt: null,
    }]);
    expect(supervised?.label).toContain('agent-runner-01 unreachable since');
    expect(supervised?.label).toContain('(link down, reconnecting, attempt 7)');
    expect(supervised?.label).not.toContain('sign-in');

    const signedOut = providerAuthBadgesForSnapshot(
      snapshot('unavailable', 'healthy', true, 'Not logged in', null, 'signed-out'), NOW,
    );
    const oneLogoutProbe = signedOut.map(status => ({ ...status, consecutiveFailures: 1 }));
    expect(providerAuthWaitReason(task, oneLogoutProbe)?.label).toContain('unreachable since');
    expect(providerAuthWaitReason(task, signedOut)?.label).not.toContain('sign-in');
    expect(providerAuthWaitReason(task, signedOut, [UP_LINK])?.label).toBe('Waiting for Claude sign-in on runner-berlin');
  });

  it('attaches a Codex device sign-in target to an unavailable Ready-card wait', () => {
    const task = {
      state: '2-ready',
      cliType: 'codex',
      executionLocation: { configuredRunnerId: 'agent-runner-01' },
    } as TaskInfo;
    const waiting = providerAuthWaitReason(task, providerAuthBadgesForSnapshot(
      snapshot('unavailable', 'healthy', true, 'Not logged in', null, 'signed-out', null, 'codex'),
      NOW,
    ), [UP_LINK]);

    expect(waiting?.signInTarget).toMatchObject({
      hostId: 'host-berlin',
      runnerId: 'agent-runner-01',
      hostName: 'runner-berlin',
    });
  });
});

function snapshot(
  advertisedStatus: string,
  healthState: 'healthy' | 'suspect' | 'draining' | 'half-open',
  isFresh: boolean,
  detail = 'Active session confirmed',
  expiresAt: string | null = null,
  signal: 'ok' | 'transient-auth-error' | 'rate-limited' | 'signed-out' | 'credentials-expiring' = 'ok',
  limitedUntil: string | null = null,
  provider = 'claude',
): TaskServerRunnerCapabilitySnapshot {
  return {
    runnerId: 'agent-runner-01',
    name: 'runner-berlin',
    hostId: 'host-berlin',
    instanceId: 'coding-1',
    runnerVersion: '1.2.0',
    protocolVersion: 2,
    status: 'active',
    registeredAt: '2026-08-01T12:00:00Z',
    lastSeenAt: '2026-08-04T11:59:50Z',
    hostAdmission: { hostId: 'host-berlin', admissionState: 'open' },
    capabilities: [{
      key: `cli-execution:${provider}`,
      category: 'cli-execution',
      advertisedStatus: 'ready',
      healthState: 'healthy',
      advertisedAt: '2026-08-04T11:59:30Z',
      freshUntil: '2026-08-04T12:02:30Z',
      isFresh: true,
      consecutiveFailures: 0,
      affectedClaims: [],
      recoveryHistory: [],
    }, {
      key: `provider-auth:${provider}`,
      category: 'provider-auth',
      advertisedStatus,
      healthState,
      advertisedAt: '2026-08-04T11:59:30Z',
      freshUntil: isFresh ? '2026-08-04T12:02:30Z' : '2026-08-04T11:58:00Z',
      isFresh,
      consecutiveFailures: signal === 'signed-out' ? 2 : healthState === 'healthy' ? 0 : 1,
      detail,
      signal,
      expiresAt,
      limitedUntil,
      affectedClaims: [],
      recoveryHistory: [],
    }],
  };
}
