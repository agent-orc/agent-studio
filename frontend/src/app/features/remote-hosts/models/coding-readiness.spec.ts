import { describe, expect, it } from 'vitest';
import { CODING_JOIN_ROUTE, codingReadiness, REPOSITORY_ACCESS_ROUTE } from './coding-readiness';
import type { RemoteHost, RemoteHostCapabilityHealth } from './remote-host.model';

const now = Date.parse('2026-12-01T12:00:00Z');
const seen = '2026-12-01T11:59:40Z';

function capability(key: string, overrides: Partial<RemoteHostCapabilityHealth> = {}): RemoteHostCapabilityHealth {
  return {
    key, category: 'executor', advertisedStatus: 'ready', healthState: 'healthy',
    advertisedAt: seen, freshUntil: '2026-12-01T12:03:00Z', isFresh: true,
    consecutiveFailures: 0, affectedClaims: [], recoveryHistory: [], ...overrides,
  };
}

function role(id: string, serviceRole: RemoteHost['serviceRole'], capabilities: RemoteHostCapabilityHealth[],
  overrides: Partial<RemoteHost> = {}): RemoteHost {
  return {
    id, name: id, role: 'remote', serviceRole, address: null, clientId: id, status: 'online', os: 'Linux',
    lastHeartbeatAt: seen, uptimeLabel: null, capabilities: [], cliQuotas: [], stats: null,
    runnerInstanceId: `${id}:instance`, capacityHostId: 'machine-b', capabilityHealth: capabilities,
    hostAdmission: { hostId: 'machine-b', admissionState: 'open' },
    ...overrides,
  };
}

const readyCoding = () => [
  capability('executor:coding'), capability('git:push'), capability('repository:credential-access'),
  capability('provider-auth:codex'), capability('cli-execution:codex'), capability('model-acceptance:codex:gpt-5.5'),
];
const review = role('machine-b-review', 'review', [
  capability('executor:review'), capability('provider-auth:codex'), capability('model-acceptance:codex:gpt-5.5'),
  capability('repository:credential-access'),
]);

describe('coding readiness (AGT-4399, H3)', () => {
  it('opens coding claims only when every coding-role proof is fresh and passed', () => {
    const coding = role('machine-b-coding', 'coding', readyCoding(), {
      projectPreflights: [{ projectId: 'PROJ-002', projectName: 'Agent Studio', registrationFingerprint: 'f',
        repositoryUrl: 'u', fetchUrl: 'u', pushUrl: 'u', status: 'ready', detail: 'ok', checkedAt: seen }],
    });
    const result = codingReadiness(review, [review, coding], now);
    expect(result.runner?.id).toBe('machine-b-coding');
    expect(result.proofs.map(proof => proof.state)).toEqual(['proved', 'proved', 'proved', 'proved', 'proved']);
    expect(result.claims).toBe('open');
    expect(result.nextOwnerStep).toBeNull();
    expect(result.proofs.find(proof => proof.key === 'model')?.detail).toBe('Accepted: gpt-5.5.');
  });

  it('never opens coding from a review-only machine and asks the Owner for a coding join', () => {
    const result = codingReadiness(review, [review], now);
    expect(result.runner).toBeNull();
    expect(result.claims).toBe('closed');
    expect(result.proofs[0]).toMatchObject({ key: 'join', state: 'missing' });
    expect(result.proofs[0].detail).toContain('review proofs never open coding');
    expect(result.proofs.slice(1).every(proof => proof.state === 'unknown')).toBe(true);
    expect(result.nextOwnerStep?.ownerAction).toEqual({ kind: 'link', label: 'Issue a coding join', href: CODING_JOIN_ROUTE });
  });

  it('keeps claims closed for a failed repository proof and links the project Git setup', () => {
    const coding = role('machine-b-coding', 'coding', readyCoding(), {
      projectPreflights: [{ projectId: 'PROJ-002', projectName: 'Agent Studio', registrationFingerprint: 'f',
        repositoryUrl: 'u', fetchUrl: 'u', pushUrl: 'u', status: 'failed', detail: 'push to origin was refused', checkedAt: seen }],
    });
    const result = codingReadiness(coding, [coding, review], now);
    expect(result.claims).toBe('closed');
    expect(result.proofs.find(proof => proof.key === 'repository')).toMatchObject({
      state: 'failed', detail: 'Agent Studio: push to origin was refused',
      ownerAction: { kind: 'link', label: 'Open Agent Studio Git setup', href: '#/projects/PROJ-002' },
    });
  });

  it('keeps claims closed for a failed credential access and offers repository authorization', () => {
    const caps = readyCoding().map(item => item.key === 'repository:credential-access'
      ? { ...item, advertisedStatus: 'unavailable', detail: 'Credential is read-only.' } : item);
    const result = codingReadiness(role('c', 'coding', caps), [], now);
    expect(result.claims).toBe('closed');
    expect(result.nextOwnerStep).toMatchObject({ key: 'repository', state: 'failed', detail: 'Credential is read-only.',
      ownerAction: { href: REPOSITORY_ACCESS_ROUTE } });
  });

  it('keeps claims closed for a signed-out provider and offers sign-in on the coding role, not the review role', () => {
    const caps = readyCoding().map(item => item.key === 'provider-auth:codex'
      ? { ...item, advertisedStatus: 'unavailable', signal: 'signed-out' as const, consecutiveFailures: 3, detail: 'Not logged in' } : item);
    const coding = role('machine-b-coding', 'coding', caps);
    const result = codingReadiness(review, [review, coding], now);
    expect(result.claims).toBe('closed');
    expect(result.nextOwnerStep).toMatchObject({ key: 'provider', state: 'failed' });
    const action = result.nextOwnerStep?.ownerAction;
    expect(action?.kind).toBe('sign-in');
    expect(action?.kind === 'sign-in' && action.badge.runnerId).toBe('machine-b-coding');
    expect(result.proofs.find(proof => proof.key === 'model')?.state).toBe('unknown');
  });

  it('offers no sign-in for a provider incident, which a new login cannot fix', () => {
    const caps = readyCoding().map(item => item.key === 'provider-auth:codex'
      ? { ...item, advertisedStatus: 'unavailable', healthOutcome: 'provider_incident' as const, detail: 'Provider incident.' } : item);
    const result = codingReadiness(role('c', 'coding', caps), [], now);
    expect(result.proofs.find(proof => proof.key === 'provider')).toMatchObject({ state: 'failed', ownerAction: null });
    expect(result.claims).toBe('closed');
  });

  it('reports stale proofs without inventing an Owner action', () => {
    const caps = readyCoding().map(item => item.key === 'git:push' || item.key.startsWith('model-acceptance:')
      ? { ...item, freshUntil: '2026-12-01T11:59:00Z' } : item);
    const result = codingReadiness(role('c', 'coding', caps), [], now);
    expect(result.proofs.find(proof => proof.key === 'repository')).toMatchObject({ state: 'stale', ownerAction: null });
    expect(result.proofs.find(proof => proof.key === 'model')?.state).toBe('stale');
    expect(result.claims).toBe('closed');
    expect(result.nextOwnerStep).toBeNull();
  });

  it('marks a coding identity without a fresh connection stale', () => {
    const result = codingReadiness(role('c', 'coding', readyCoding(), { lastHeartbeatAt: '2026-12-01T11:50:00Z' }), [], now);
    expect(result.proofs[0]).toMatchObject({ key: 'join', state: 'stale', ownerAction: null });
    expect(result.claims).toBe('closed');
  });

  it('reads the coding role, not the machine aggregate that carries the review heartbeat', () => {
    const coding = role('machine-b-coding', 'coding', readyCoding(), { lastHeartbeatAt: '2026-12-01T11:50:00Z' });
    const machine = { ...coding, name: 'machine-b', lastHeartbeatAt: review.lastHeartbeatAt };
    const result = codingReadiness(machine, [coding, review], now);
    expect(result.proofs[0]).toMatchObject({ key: 'join', state: 'stale' });
    expect(result.claims).toBe('closed');
  });

  it('keeps claims closed while the host is drained even with every proof passed', () => {
    const result = codingReadiness(role('c', 'coding', readyCoding(), {
      hostAdmission: { hostId: 'machine-b', admissionState: 'operator-draining' },
    }), [], now);
    expect(result.claims).toBe('closed');
    expect(result.claimsDetail).toBe('Host admission is operator-draining.');
  });

  it('reports a refused named model as failed', () => {
    const caps = readyCoding().map(item => item.key.startsWith('model-acceptance:')
      ? { ...item, advertisedStatus: 'unavailable', detail: 'Model not available for this account.' } : item);
    const result = codingReadiness(role('c', 'coding', caps), [], now);
    expect(result.proofs.find(proof => proof.key === 'model')).toMatchObject({
      state: 'failed', detail: 'Model not available for this account.' });
  });
});
