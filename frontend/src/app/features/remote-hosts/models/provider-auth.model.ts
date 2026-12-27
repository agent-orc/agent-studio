import type { TaskInfo } from '../../../models/task.model';
import type {
  CapabilityRecoveryEvent,
  RemoteHost,
  RemoteHostCapabilityHealth,
  TaskServerRunnerCapabilitySnapshot,
  RemoteRunnerLinkHealth,
} from './remote-host.model';
import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

export type ProviderAuthDisplayState = 'ok' | 'retrying' | 'limited' | 'expiring' | 'unavailable' | 'unknown';

export interface ProviderAuthBadge {
  id: string;
  provider: string;
  providerLabel: string;
  runnerId: string;
  hostId: string;
  hostName: string;
  aliases: readonly string[];
  state: ProviderAuthDisplayState;
  signal: RemoteHostCapabilityHealth['signal'];
  healthOutcome?: RemoteHostCapabilityHealth['healthOutcome'];
  credentialHealth?: RemoteHostCapabilityHealth['credentialHealth'];
  serviceAvailability?: RemoteHostCapabilityHealth['serviceAvailability'];
  detail: string;
  advertisedAt: string | null;
  lastSeenAt: string | null;
  consecutiveFailures: number;
  reachable: boolean;
  expiresAt: string | null;
  expiresSoon: boolean;
  expiryLabel: string | null;
  limitedUntil: string | null;
  history: readonly CapabilityRecoveryEvent[];
  acceptedModels?: readonly string[];
  /** Models the host did not prove, with the probe's reason (unknown model, refused, timed out). */
  unprovenModels?: readonly ModelAcceptanceIssue[];
}

export interface ModelAcceptanceIssue {
  model: string;
  status: string;
  detail: string;
}

/** Non-ready model-acceptance entries of one provider, ordered by model id. */
export function unprovenModels(
  capabilities: readonly Pick<RemoteHostCapabilityHealth, 'key' | 'advertisedStatus' | 'isFresh' | 'detail'>[],
  provider: string,
): ModelAcceptanceIssue[] {
  const prefix = `model-acceptance:${provider}:`;
  return capabilities
    .filter(item => item.key.startsWith(prefix) && !(item.advertisedStatus === 'ready' && item.isFresh))
    .map(item => ({
      model: item.key.slice(prefix.length),
      status: item.advertisedStatus,
      detail: item.detail?.trim() || 'The host gave no reason.',
    }))
    .sort((a, b) => a.model.localeCompare(b.model));
}

export function providerSignInLabel(badge: ProviderAuthBadge): string | null {
  if (!['codex', 'claude'].includes(badge.provider)) return null;
  if (badge.state === 'unavailable'
    && badge.healthOutcome !== 'credential_invalid'
    && !(badge.healthOutcome == null && badge.signal === 'signed-out' && badge.consecutiveFailures >= 2)) return null;
  if (badge.state !== 'unavailable' && badge.state !== 'expiring') return null;
  return badge.provider === 'codex' ? 'Sign in Codex' : 'Sign in Claude';
}

/** Provider login state on the shared indicator (docs/quality/design/status-indicator.md). */
export function providerAuthTone(state: ProviderAuthDisplayState): StatusTone {
  switch (state) {
    case 'ok': return 'success';
    case 'retrying': return 'running';
    case 'limited':
    case 'expiring': return 'warning';
    case 'unavailable': return 'danger';
    default: return 'neutral';
  }
}

export function providerLoginStateLabel(badge: ProviderAuthBadge): string {
  if (badge.state === 'limited') return 'rate limited';
  if (badge.state === 'unavailable' && badge.signal === 'sign-in-expired') return 'sign-in expired';
  if (badge.state === 'unavailable' && badge.signal === 'interactive-sign-in-unsupported') return 'long-lived token required';
  if (badge.state === 'unavailable' && badge.healthOutcome === 'credential_invalid') return 'expired';
  if (badge.state === 'unavailable' && badge.signal === 'signed-out') return 'missing';
  return badge.state;
}

export interface ProviderAuthWaitReason {
  provider: string;
  label: string;
  tooltip: string;
  hostNames: readonly string[];
  signInTarget: CodexSignInTarget | null;
  claudeSignInTarget: ClaudeSignInTarget | null;
}

export interface ProviderAuthProvisioningRequest {
  sshTarget: string;
  runnerId: string;
  environmentVariable: 'CLAUDE_CODE_OAUTH_TOKEN' | 'ANTHROPIC_API_KEY';
  secret: string;
  idempotencyKey?: string;
}

export interface ProviderAuthProvisioningResponse {
  provider: string;
  environmentVariable: string;
  host: string;
  state: 'awaiting-probe' | 'installed-awaiting-runner';
  detail: string;
  requestedAt: string;
  restartedServices: readonly string[];
  processEnvironmentVerified: boolean;
  operationId?: string | null;
}

export interface CodexSignInTarget {
  hostId: string;
  runnerId: string;
  hostName: string;
  aliases: readonly string[];
  sshTarget?: string | null;
  baselineAdvertisedAt: string | null;
  codexEntryId?: number;
}

/** Providers the one Task Server device sign-in service runs on an execution host. */
export type DeviceLoginProvider = 'codex' | 'claude';

export interface DeviceLoginStartResponse {
  handle: string;
  state: 'queued' | 'running' | 'completed' | 'failed';
  verificationUrl: string | null;
  userCode: string | null;
  sessionKey: string;
  expiresAt: string;
}

/**
 * The Claude code-return step (AGT-3243): `awaiting` once the host published the sign-in URL,
 * `submitted` after the Owner pasted the authorization code, `delivered` after the host took it.
 */
export type DeviceLoginCodeState = 'awaiting' | 'submitted' | 'delivered';

export interface DeviceLoginStatusResponse {
  handle: string;
  state: 'queued' | 'running' | 'completed' | 'failed';
  detail: string | null;
  verificationUrl: string | null;
  userCode: string | null;
  expiresAt: string;
  /** Absent for a session that takes no code back, such as Codex. */
  codeState?: DeviceLoginCodeState | null;
}

export interface ClaudeSignInTarget {
  hostId: string;
  runnerId: string;
  hostName: string;
  aliases: readonly string[];
  sshTarget?: string | null;
  baselineAdvertisedAt: string | null;
  /** R1 renews the environment setup token; R2 a native CLI login. Defaults to environment. */
  mode?: ClaudeSignInMode;
}

export type ClaudeSignInMode = 'environment' | 'native';

export interface ClaudeSignInStartResponse {
  handle: string;
  state: 'pending';
  verificationUrl: string;
  expiresAt: string;
}

export interface ClaudeSignInStatusResponse {
  handle: string;
  state: 'pending' | 'completed' | 'failed';
  detail: string;
  requestedAt: string;
  expiresAt: string;
  completedAt: string | null;
}

const PROVIDER_AUTH_PREFIX = 'provider-auth:';
const CLI_EXECUTION_PREFIX = 'cli-execution:';
const REACHABLE_RUNNER_MS = 5 * 60_000;
export const PROVIDER_AUTH_EXPIRY_WARNING_MS = 14 * 24 * 60 * 60_000;

export function providerAuthBadgesForSnapshot(
  snapshot: TaskServerRunnerCapabilitySnapshot,
  nowMs: number,
): ProviderAuthBadge[] {
  const providers = providerNames(snapshot.capabilities);
  return providers.map(provider => {
    const capability = snapshot.capabilities.find(item => item.key === `${PROVIDER_AUTH_PREFIX}${provider}`);
    const badge = badgeFromCapability(
      provider,
      capability,
      snapshot.runnerId,
      snapshot.hostId,
      snapshot.name,
      [snapshot.runnerId, snapshot.hostId, snapshot.name],
      snapshot.status === 'active' && isRecent(snapshot.lastSeenAt, nowMs),
      snapshot.lastSeenAt,
      nowMs,
    );
    const prefix = `model-acceptance:${provider}:`;
    return {
      ...badge,
      acceptedModels: snapshot.capabilities
        .filter(item => item.key.startsWith(prefix)
          && item.advertisedStatus === 'ready' && item.isFresh)
        .map(item => item.key.slice(prefix.length))
        .sort(),
      unprovenModels: unprovenModels(snapshot.capabilities, provider),
    };
  });
}

export function providerAuthBadgesForHost(host: RemoteHost, nowMs: number): ProviderAuthBadge[] {
  const capabilities = host.capabilityHealth ?? [];
  return providerNames(capabilities).map(provider => ({ ...badgeFromCapability(
    provider,
    capabilities.find(item => item.key === `${PROVIDER_AUTH_PREFIX}${provider}`),
    host.id,
    host.capacityHostId ?? host.id,
    host.name,
    [host.id, host.clientId, host.capacityHostId ?? '', host.name],
    host.status !== 'offline' && host.status !== 'retired' && isRecent(host.lastHeartbeatAt, nowMs),
    host.runnerLink?.lastHeartbeatAt ?? host.lastHeartbeatAt,
    nowMs,
  ), acceptedModels: capabilities.filter(item => item.key.startsWith(`model-acceptance:${provider}:`)
    && item.advertisedStatus === 'ready' && item.isFresh)
    .map(item => item.key.slice(`model-acceptance:${provider}:`.length)).sort(),
  unprovenModels: unprovenModels(capabilities, provider) }));
}

export function providerAuthWaitReason(
  task: TaskInfo,
  statuses: readonly ProviderAuthBadge[],
  links: readonly RemoteRunnerLinkHealth[] = [],
): ProviderAuthWaitReason | null {
  if (task.state !== '2-ready' || !task.cliType) return null;
  const configuredRunner = task.executionLocation?.configuredRunnerId
    ?? (task.executionLocation?.state === 'queued-remote' ? task.executionLocation.runnerId : null);

  const provider = task.cliType.trim().toLowerCase();
  const candidates = statuses.filter(status =>
    status.provider === provider
    && (!configuredRunner
      || status.aliases.some(alias => alias.toLowerCase() === configuredRunner.toLowerCase())));
  if (candidates.some(status =>
    status.reachable && ['ok', 'retrying', 'expiring'].includes(status.state)
    && status.healthOutcome !== 'provider_incident'
    && status.healthOutcome !== 'indeterminate'
    && status.healthOutcome !== 'network_failure')) return null;

  const providerLabel = label(provider);
  const hostNames = [...new Set(candidates.map(status => status.hostName).filter(Boolean))];
  const target = hostNames.length > 0
    ? hostNames.join(', ')
    : configuredRunner ?? 'an execution host';
  const limited = candidates.find(status => status.state === 'limited');
  const incident = candidates.find(status => status.reachable && status.healthOutcome === 'provider_incident');
  const diagnosing = candidates.find(status => status.reachable && status.healthOutcome === 'indeterminate');
  const network = candidates.find(status => status.reachable && status.healthOutcome === 'network_failure');
  const unavailable = candidates.filter(status => status.reachable
    && status.state === 'unavailable'
    && (status.healthOutcome === 'credential_invalid'
      || (!status.healthOutcome && status.signal === 'signed-out' && status.consecutiveFailures >= 2)));
  const matchingLinks = links.filter(link => !configuredRunner
    || link.runnerId.toLowerCase() === configuredRunner.toLowerCase()
  );
  const blockingLink = matchingLinks.find(link => link.state !== 'up');
  const providerTextAllowed = !configuredRunner || matchingLinks.some(link => link.state === 'up');
  const lastSeenAt = [...candidates.map(status => status.lastSeenAt), ...matchingLinks.map(link => link.lastHeartbeatAt)]
    .filter((value): value is string => !!value)
    .sort()
    .at(-1) ?? null;
  const detail = unavailable.length > 0
    ? unavailable.map(status => `${status.hostName}: ${status.detail}`).join('\n')
    : candidates.length > 0
      ? candidates.map(status => `${status.hostName}: ${status.detail}`).join('\n')
      : configuredRunner
        ? `No reachable ${configuredRunner} capability snapshot advertises provider-auth:${provider}.`
        : `No reachable runner capability snapshot advertises provider-auth:${provider}.`;
  return {
    provider,
    label: blockingLink
      ? linkWaitLabel(blockingLink)
      : providerTextAllowed && limited
      ? `${providerLabel} rate-limited on ${target}${limited.limitedUntil ? ` until ${limited.limitedUntil}` : ''}`
      : providerTextAllowed && incident
        ? `${providerLabel} provider incident on ${target}; retrying`
      : providerTextAllowed && diagnosing
        ? `Diagnosing ${providerLabel} access on ${target}`
      : providerTextAllowed && network
        ? `${providerLabel} provider connection unavailable on ${target}`
      : providerTextAllowed && unavailable.length > 0
        ? `Waiting for ${providerLabel} sign-in on ${target}`
        : `${target} unreachable since ${lastSeenAt ?? 'no heartbeat was recorded'} (no runner heartbeat; Task Server link or runner service down)`,
    tooltip: blockingLink
      ? `${blockingLink.lastError ?? 'No fresh runner heartbeat is available.'}\nThe Task Server owns recovery for this link.`
      : providerTextAllowed && limited
      ? `${limited.detail}\nThe task stays Ready and retries automatically after the provider limit.`
      : providerTextAllowed && incident
        ? `${incident.detail}\nThe task stays Ready while the provider cohort retries. No sign-in is needed.`
      : providerTextAllowed && diagnosing
        ? `${diagnosing.detail}\nThe task stays Ready while diagnosis continues.`
      : providerTextAllowed && network
        ? `${network.detail}\nThe task stays Ready while connectivity recovers.`
      : providerTextAllowed && unavailable.length > 0
        ? `${detail}\nTwo consecutive provider probes reported an explicit logout. The task stays Ready until sign-in is restored.`
        : `${detail}\nNo fresh runner heartbeat is available. Check the Task Server link and runner services.`,
    hostNames: hostNames.length > 0 ? hostNames : configuredRunner ? [configuredRunner] : [],
    signInTarget: !blockingLink && providerTextAllowed && provider === 'codex' && unavailable.length > 0
      ? signInTarget(unavailable[0])
      : null,
    claudeSignInTarget: provider === 'claude' && unavailable.length > 0
      ? claudeSignInTarget(unavailable[0])
      : null,
  };
}

/** Model-specific CLI floor shown on a Ready card before generic auth/link waits. */
export function modelCliVersionWaitReason(
  task: TaskInfo,
  snapshots: readonly TaskServerRunnerCapabilitySnapshot[],
): ProviderAuthWaitReason | null {
  if (task.state !== '2-ready' || task.model !== 'gpt-6-astra') return null;
  const configuredRunner = task.executionLocation?.configuredRunnerId
    ?? (task.executionLocation?.state === 'queued-remote' ? task.executionLocation.runnerId : null);
  const candidates = snapshots.filter(snapshot => !configuredRunner
    || [snapshot.runnerId, snapshot.hostId, snapshot.name]
      .some(alias => alias.toLowerCase() === configuredRunner.toLowerCase()));
  const blocked = candidates
    .map(snapshot => ({ snapshot, cli: snapshot.installedClis?.find(cli => cli.name === 'codex') }))
    .filter((item): item is { snapshot: TaskServerRunnerCapabilitySnapshot; cli: NonNullable<typeof item.cli> } =>
      !!item.cli && semverBelow(item.cli.version, '0.153.0'));
  if (!blocked.length) return null;
  const item = blocked[0];
  const label = `Needs codex-cli ≥ 0.153 (host has ${item.cli.version})`;
  return {
    provider: 'codex',
    label,
    tooltip: `${label}. Update CLIs on ${item.snapshot.hostId} to make gpt-6-astra available.`,
    hostNames: [item.snapshot.name],
    signInTarget: null,
    claudeSignInTarget: null,
  };
}

function semverBelow(installed: string, minimum: string): boolean {
  const parse = (value: string) => value.replace(/^v/i, '').split(/[+-]/, 1)[0]
    .split('.').map(part => Number.parseInt(part, 10));
  const left = parse(installed);
  const right = parse(minimum);
  if (left.some(Number.isNaN) || right.some(Number.isNaN)) return false;
  for (let index = 0; index < 3; index += 1) {
    const compared = (left[index] ?? 0) - (right[index] ?? 0);
    if (compared !== 0) return compared < 0;
  }
  return installed.includes('-') && !minimum.includes('-');
}

function linkWaitLabel(link: RemoteRunnerLinkHealth): string {
  const unreachableSince = link.unreachableSince ?? link.since;
  const since = new Date(unreachableSince);
  const time = Number.isNaN(since.getTime())
    ? unreachableSince
    : since.toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit', hour12: false });
  const state = link.state === 'reconnecting'
    ? `link down, reconnecting, attempt ${link.attempt}`
    : link.state === 'connecting'
      ? `link down, connecting, attempt ${link.attempt}`
      : link.state === 'down'
        ? `link down, attempt ${link.attempt}`
        : `link ${link.state}`;
  return `${link.runnerId} unreachable since ${time} (${state})`;
}

export function signInTarget(badge: ProviderAuthBadge, sshTarget?: string | null): CodexSignInTarget {
  return {
    hostId: badge.hostId || badge.runnerId,
    runnerId: badge.runnerId,
    hostName: badge.hostName,
    aliases: badge.aliases,
    sshTarget,
    baselineAdvertisedAt: badge.advertisedAt,
  };
}

export function claudeSignInTarget(badge: ProviderAuthBadge, sshTarget?: string | null): ClaudeSignInTarget {
  return {
    hostId: badge.hostId || badge.runnerId,
    runnerId: badge.runnerId,
    hostName: badge.hostName,
    aliases: badge.aliases,
    sshTarget,
    baselineAdvertisedAt: badge.advertisedAt,
  };
}

function providerNames(capabilities: readonly RemoteHostCapabilityHealth[]): string[] {
  return [...new Set(capabilities
    .map(capability => {
      if (capability.key.startsWith(PROVIDER_AUTH_PREFIX)) return capability.key.slice(PROVIDER_AUTH_PREFIX.length);
      if (capability.key.startsWith(CLI_EXECUTION_PREFIX)) return capability.key.slice(CLI_EXECUTION_PREFIX.length);
      return '';
    })
    .filter(Boolean))]
    .sort();
}

function badgeFromCapability(
  provider: string,
  capability: RemoteHostCapabilityHealth | undefined,
  runnerId: string,
  hostId: string,
  hostName: string,
  aliases: readonly string[],
  runnerReachable: boolean,
  runnerLastSeenAt: string | null,
  nowMs: number,
): ProviderAuthBadge {
  const expiresAt = capability?.expiresAt ?? null;
  const limitedUntil = capability?.limitedUntil ?? null;
  const expiryMs = expiresAt ? Date.parse(expiresAt) : Number.NaN;
  const expired = Number.isFinite(expiryMs) && expiryMs <= nowMs;
  const expiresSoon = Number.isFinite(expiryMs)
    && expiryMs > nowMs
    && expiryMs - nowMs <= PROVIDER_AUTH_EXPIRY_WARNING_MS;
  let state: ProviderAuthDisplayState;
  if (!capability || !capability.isFresh || !runnerReachable) state = 'unknown';
  else if (capability.healthOutcome === 'quota_exhausted'
    || capability.signal === 'rate-limited' || capability.advertisedStatus === 'limited') state = 'limited';
  else if (capability.healthOutcome === 'provider_incident'
    || capability.healthOutcome === 'indeterminate'
    || capability.healthOutcome === 'network_failure') state = 'retrying';
  else if (capability.healthOutcome === 'credential_invalid') state = 'unavailable';
  else if (capability.advertisedStatus !== 'ready'
    || capability.healthState !== 'healthy') state = 'unavailable';
  else if (capability.signal === 'transient-auth-error') state = 'retrying';
  else if (capability.signal === 'credentials-expiring' || expiresSoon || expired) state = 'expiring';
  else state = 'ok';

  const detail = capability
    ? !capability.isFresh
      ? `The last provider probe expired at ${capability.freshUntil}. ${capability.detail ?? capability.reason ?? ''}`.trim()
      : expired
        ? capability.detail ?? `Credential metadata expired at ${expiresAt}, but the latest provider probe remains active.`
        : capability.reason || capability.detail || `provider-auth:${provider} is ${capability.advertisedStatus}.`
    : `No provider-auth:${provider} capability was advertised for this CLI.`;
  return {
    id: `${runnerId}:${provider}`,
    provider,
    providerLabel: label(provider),
    runnerId,
    hostId,
    hostName,
    aliases: aliases.filter(Boolean),
    state,
    signal: capability?.signal ?? null,
    healthOutcome: capability?.healthOutcome ?? null,
    credentialHealth: capability?.credentialHealth ?? null,
    serviceAvailability: capability?.serviceAvailability ?? null,
    detail,
    advertisedAt: capability?.advertisedAt ?? null,
    lastSeenAt: runnerLastSeenAt,
    consecutiveFailures: capability?.consecutiveFailures ?? 0,
    reachable: runnerReachable && !!capability?.isFresh,
    expiresAt,
    expiresSoon,
    expiryLabel: Number.isFinite(expiryMs) ? expiryDistance(expiryMs - nowMs) : null,
    limitedUntil,
    history: capability?.recoveryHistory ?? [],
  };
}

function isRecent(value: string | null | undefined, nowMs: number): boolean {
  if (!value) return false;
  const observed = Date.parse(value);
  return Number.isFinite(observed) && nowMs - observed <= REACHABLE_RUNNER_MS;
}

function expiryDistance(remainingMs: number): string {
  if (remainingMs <= 0) return 'Expired';
  const days = Math.max(1, Math.ceil(remainingMs / (24 * 60 * 60_000)));
  return `Expires in ${days} ${days === 1 ? 'day' : 'days'}`;
}

function label(provider: string): string {
  if (provider === 'claude') return 'Claude';
  if (provider === 'codex') return 'Codex';
  return provider ? provider[0].toUpperCase() + provider.slice(1) : 'Provider';
}
