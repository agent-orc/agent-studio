import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { providerAuthBadgesForHost, providerSignInLabel, type ProviderAuthBadge } from './provider-auth.model';
import type { RemoteHost, RemoteHostCapabilityHealth } from './remote-host.model';

/**
 * Coding readiness of one machine (AGT-4399, slice H3 of the coding hosts Dossier AGT-4152).
 *
 * A read-only projection of proofs the Task Server and the coding role already report: the
 * role's own join, its coding executor, repository push and project origin proofs, its provider
 * device login and a named-model acceptance. It never grants anything. Claims stay closed in
 * this view until every proof is fresh and passed, matching the Task Server placement gates
 * that refuse a role without these capabilities.
 *
 * D2: coding, review and gates may share a machine with separate identities, so only the
 * coding role's own proofs count; a review role's login or read proof never opens coding.
 * D3: provider sign-ins are native per host and role, so the sign-in action targets the
 * coding role, never a sibling review role.
 */
export type CodingProofState = 'proved' | 'missing' | 'failed' | 'stale' | 'unknown';
export type CodingProofKey = 'join' | 'executor' | 'repository' | 'provider' | 'model';

/** An Owner-only step. Links reuse existing Owner routes; sign-in reuses the existing device-login dialogs. */
export type CodingOwnerAction =
  | { kind: 'link'; label: string; href: string }
  | { kind: 'sign-in'; label: string; badge: ProviderAuthBadge };

export interface CodingProof {
  key: CodingProofKey;
  label: string;
  state: CodingProofState;
  detail: string;
  checkedAt: string | null;
  ownerAction: CodingOwnerAction | null;
}

export interface CodingReadiness {
  /** The coding role identity on this machine, or null when the machine has none. */
  runner: RemoteHost | null;
  claims: 'open' | 'closed';
  claimsDetail: string;
  proofs: readonly CodingProof[];
  /** The first proof in journey order that an Owner step can resolve. */
  nextOwnerStep: CodingProof | null;
}

/** Existing Owner routes. First run issues the step-up guarded join; GitHub authorizes repository access. */
export const CODING_JOIN_ROUTE = '#/workspace/settings/first-run';
export const REPOSITORY_ACCESS_ROUTE = '#/workspace/settings/github';
const CONNECTION_FRESH_MS = 90_000;

function isCodingRole(host: RemoteHost): boolean {
  return host.role === 'remote' && host.status !== 'retired'
    && (host.serviceRole === 'coding' || host.serviceRole === 'runner' || host.serviceRole === undefined);
}

/**
 * The selected role when it codes, otherwise the machine's coding role. A selected machine row is
 * an aggregate that carries the latest heartbeat of any role, so the role's own record is used.
 */
export function codingRunnerFor(selected: RemoteHost, roles: readonly RemoteHost[]): RemoteHost | null {
  const own = roles.find(role => role.id === selected.id) ?? selected;
  return [own, ...roles].find(isCodingRole) ?? null;
}

/** Freshness uses both the server verdict and its deadline, so a page left open turns stale. */
export function capabilityProofState(capability: RemoteHostCapabilityHealth | undefined, now: number): CodingProofState {
  if (!capability) return 'missing';
  const freshUntil = Date.parse(capability.freshUntil);
  if (!capability.isFresh || !Number.isFinite(freshUntil) || freshUntil <= now) return 'stale';
  return capability.advertisedStatus === 'ready' && capability.healthState === 'healthy' ? 'proved' : 'failed';
}

function proof(key: CodingProofKey, label: string, state: CodingProofState, detail: string,
  checkedAt: string | null = null, ownerAction: CodingOwnerAction | null = null): CodingProof {
  return { key, label, state, detail, checkedAt, ownerAction };
}

const LABELS: Record<CodingProofKey, string> = {
  join: 'Coding identity',
  executor: 'Coding executor',
  repository: 'Repository push',
  provider: 'Provider login',
  model: 'Named model',
};

function joinProof(runner: RemoteHost | null, roles: readonly RemoteHost[], now: number): CodingProof {
  const issue: CodingOwnerAction = { kind: 'link', label: 'Issue a coding join', href: CODING_JOIN_ROUTE };
  if (!runner) {
    const reviewOnly = roles.some(role => role.serviceRole === 'review' && role.status !== 'retired');
    return proof('join', LABELS.join, 'missing', reviewOnly
      ? 'This machine has a review identity only. Coding needs its own role identity; review proofs never open coding.'
      : 'No coding role identity is enrolled on this machine.', null, issue);
  }
  if (!runner.runnerInstanceId || !runner.capacityHostId) {
    return proof('join', LABELS.join, 'missing',
      'The coding role has not exchanged a join or advertised its Task Server identity yet.', null, issue);
  }
  const seen = runner.lastHeartbeatAt ? Date.parse(runner.lastHeartbeatAt) : Number.NaN;
  if (runner.status === 'offline' || !Number.isFinite(seen) || now - seen > CONNECTION_FRESH_MS) {
    return proof('join', LABELS.join, 'stale',
      'The coding identity is enrolled but has no fresh connection. Restore its Task Server route.',
      runner.lastHeartbeatAt ?? null);
  }
  return proof('join', LABELS.join, 'proved',
    `Coding identity ${runner.clientId || runner.id} on ${runner.capacityHostId}.`, runner.lastHeartbeatAt ?? null);
}

function capabilityDetail(capability: RemoteHostCapabilityHealth | undefined, fallback: string): string {
  return capability?.reason || capability?.detail || fallback;
}

function executorProof(runner: RemoteHost, now: number): CodingProof {
  const capability = runner.capabilityHealth?.find(item => item.key === 'executor:coding');
  const state = capabilityProofState(capability, now);
  const detail = state === 'proved' ? 'The coding executor is advertised and healthy.'
    : state === 'stale' ? 'The coding executor advertisement is stale.'
      : capabilityDetail(capability, 'The coding role does not advertise executor:coding.');
  return proof('executor', LABELS.executor, state, detail, capability?.advertisedAt ?? null);
}

function repositoryProof(runner: RemoteHost, now: number): CodingProof {
  const authorize: CodingOwnerAction = { kind: 'link', label: 'Authorize repository access', href: REPOSITORY_ACCESS_ROUTE };
  const capabilities = runner.capabilityHealth ?? [];
  const access = capabilities.find(item => item.key === 'repository:credential-access');
  if (access && capabilityProofState(access, now) === 'failed') {
    return proof('repository', LABELS.repository, 'failed',
      capabilityDetail(access, 'The coding credential lacks repository access.'), access.advertisedAt, authorize);
  }
  const push = capabilities.find(item => item.key === 'git:push');
  const pushState = capabilityProofState(push, now);
  if (pushState !== 'proved') {
    const detail = pushState === 'missing' ? 'No push proof to task branches is reported.'
      : pushState === 'stale' ? 'The push proof is stale; the role re-probes on its next advertisement.'
        : capabilityDetail(push, 'Push to task branches failed.');
    return proof('repository', LABELS.repository, pushState, detail, push?.advertisedAt ?? null,
      pushState === 'stale' ? null : authorize);
  }
  const failed = (runner.projectPreflights ?? []).filter(item => item.status === 'failed');
  if (failed.length) {
    const first = failed[0];
    return proof('repository', LABELS.repository, 'failed',
      failed.map(item => `${item.projectName}: ${item.detail}`).join(' '), first.checkedAt,
      { kind: 'link', label: `Open ${first.projectName} Git setup`, href: `#/projects/${encodeURIComponent(first.projectId)}` });
  }
  const proved = (runner.projectPreflights ?? []).length;
  return proof('repository', LABELS.repository, 'proved', proved
    ? `Push to task branches verified; ${proved} project ${proved === 1 ? 'origin' : 'origins'} proved.`
    : 'Push to task branches verified.', push?.advertisedAt ?? null);
}

/** The coding role's best provider login: a proved one first, then the first reported. */
function providerOf(runner: RemoteHost, now: number) {
  const capabilities = runner.capabilityHealth ?? [];
  const badges = providerAuthBadgesForHost(runner, now);
  const rows = badges.map(badge => {
    const capability = capabilities.find(item => item.key === `provider-auth:${badge.provider}`);
    return { badge, capability, state: capabilityProofState(capability, now) };
  });
  return rows.find(row => row.state === 'proved') ?? rows[0] ?? null;
}

function providerProof(provider: ReturnType<typeof providerOf>): CodingProof {
  if (!provider) return proof('provider', LABELS.provider, 'missing',
    'The coding role reports no provider login. The Owner signs in once the role advertises its provider.');
  const { badge, capability, state } = provider;
  const name = badge.providerLabel;
  if (state === 'proved') return proof('provider', LABELS.provider, 'proved',
    `${name} is signed in on the coding role.`, capability?.advertisedAt ?? null);
  // The shared sign-in rule: only a confirmed sign-out, invalid or expiring login needs the Owner's
  // device login; a provider incident, quota or network failure does not.
  const signIn: CodingOwnerAction | null = providerSignInLabel(badge)
    ? { kind: 'sign-in', label: `Sign in ${name} on this coding role`, badge } : null;
  const detail = state === 'stale' ? `The ${name} login proof is stale.`
    : state === 'missing' ? `${name} is installed but no login proof is reported.`
      : capabilityDetail(capability, `${name} login failed.`);
  return proof('provider', LABELS.provider, state, detail, capability?.advertisedAt ?? null,
    state === 'stale' ? null : signIn);
}

function modelProof(runner: RemoteHost, provider: ReturnType<typeof providerOf>, now: number): CodingProof {
  if (!provider || provider.state !== 'proved') return proof('model', LABELS.model, 'unknown',
    'A named model is probed only after a passed provider login.');
  const prefix = `model-acceptance:${provider.badge.provider}:`;
  const rows = (runner.capabilityHealth ?? []).filter(item => item.key.startsWith(prefix))
    .map(item => ({ model: item.key.slice(prefix.length), item, state: capabilityProofState(item, now) }));
  const accepted = rows.filter(row => row.state === 'proved');
  const latest = (list: typeof rows) => list.map(row => row.item.advertisedAt).sort().at(-1) ?? null;
  if (accepted.length) return proof('model', LABELS.model, 'proved',
    `Accepted: ${accepted.map(row => row.model).sort().join(', ')}.`, latest(accepted));
  const name = provider.badge.providerLabel;
  if (!rows.length) return proof('model', LABELS.model, 'missing', `No named-model probe is reported for ${name}.`);
  const failed = rows.find(row => row.state === 'failed');
  if (failed) return proof('model', LABELS.model, 'failed',
    capabilityDetail(failed.item, `${name} refused ${failed.model}.`), latest(rows));
  return proof('model', LABELS.model, 'stale', `The ${name} named-model proof is stale.`, latest(rows));
}

/** Compose one machine's coding readiness from its selected role and sibling roles. */
export function codingReadiness(selected: RemoteHost, roles: readonly RemoteHost[], now: number): CodingReadiness {
  const runner = codingRunnerFor(selected, roles);
  const join = joinProof(runner, [selected, ...roles], now);
  const proofs: CodingProof[] = [join];
  if (!runner) {
    for (const key of ['executor', 'repository', 'provider', 'model'] as const) {
      proofs.push(proof(key, LABELS[key], 'unknown', 'Not observable until a coding role identity exists.'));
    }
  } else {
    const provider = providerOf(runner, now);
    proofs.push(executorProof(runner, now), repositoryProof(runner, now), providerProof(provider),
      modelProof(runner, provider, now));
  }
  const blocking = proofs.find(item => item.state !== 'proved');
  const admission = runner?.hostAdmission?.admissionState;
  const claims = !blocking && admission === 'open' ? 'open' : 'closed';
  const claimsDetail = blocking
    ? `${blocking.label}: ${blocking.state}.`
    : admission === 'open' ? 'Every coding proof is fresh and passed.'
      : `Host admission is ${admission ?? 'unreported'}.`;
  return { runner, claims, claimsDetail, proofs, nextOwnerStep: proofs.find(item => item.state !== 'proved' && item.ownerAction) ?? null };
}

export function codingProofTone(state: CodingProofState): StatusTone {
  switch (state) {
    case 'proved': return 'success';
    case 'failed': return 'danger';
    case 'missing':
    case 'stale': return 'warning';
    default: return 'neutral';
  }
}
