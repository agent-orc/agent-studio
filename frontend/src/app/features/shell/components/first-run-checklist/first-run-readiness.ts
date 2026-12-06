import { latestRepositoryProbes, type RepositoryStatus } from '../../../remote-hosts/models/deployment-checkpoints';
import type { ProviderAuthBadge } from '../../../remote-hosts/models/provider-auth.model';
import type { RemoteHost } from '../../../remote-hosts/models/remote-host.model';
import { providerBadgeReady } from './first-run-checklist.models';

interface Candidate {
  host?: RemoteHost;
  provider?: ProviderAuthBadge;
  providerReason?: string;
  gitReason?: string;
}

function repositoryReason(probe: RepositoryStatus['probes'][number] | undefined, coding: boolean, now: number): string | undefined {
  if (!probe) return 'Repository probe is missing.';
  if (!(now - Date.parse(probe.observedAt) < 10 * 60_000)) return 'Repository probe is stale.';
  if (probe.admitted && (probe.verdict === 'admitted' || (!coding && probe.verdict === 'admitted-read'))) return;
  switch (probe.verdict) {
    case 'origin-mismatch': return 'The observed remote differs from the registered origin.';
    case 'fallback-remote-only': return 'The probe used a fallback remote.';
    case 'admitted-read':
    case 'push-failed': return 'Push to the registered origin was not verified.';
    case 'fetch-failed': return 'Fetch from the registered origin failed.';
    default: return 'Origin access has not been admitted.';
  }
}

const ready = (candidate: Candidate) => !candidate.gitReason && !candidate.providerReason;
const best = (candidates: Candidate[], missing: string): Candidate =>
  candidates.find(ready) ?? candidates.find(candidate => !candidate.providerReason)
  ?? candidates[0] ?? { gitReason: missing, providerReason: missing };

export function scheduleCapabilityExpiry(hosts: readonly RemoteHost[], now: number, onExpiry: () => void) {
  let next = Infinity;
  for (const host of hosts) {
    for (const capability of host.capabilityHealth ?? []) {
      const expires = Date.parse(capability.freshUntil);
      if (capability.isFresh && expires > now) next = Math.min(next, expires);
    }
  }
  if (!Number.isFinite(next)) return;
  const timer = setTimeout(onExpiry, Math.max(0, next - Date.now()));
  return () => clearTimeout(timer);
}

/** Keep provider and origin evidence on the same runner identity for each required role. */
export function firstRunReadiness(status: RepositoryStatus | null, hosts: readonly RemoteHost[],
  badges: readonly ProviderAuthBadge[], local: boolean, now: number) {
  const placement = status?.codingPlacement;
  const requirements = placement?.requiredCapabilities ?? [];
  const requiredProviders = requirements.filter(key => /^(cli-execution|provider-auth):/.test(key))
    .map(key => key.split(':')[1]);
  const probes = status ? latestRepositoryProbes(status) : [];
  const projectHosts = hosts.filter(host => local || (host.projectPolicy
    ? host.projectPolicy.allowAllProjects || host.projectPolicy.allowedProjectIds.includes(status?.registration.projectId ?? '')
    : !status?.requireHostProjectPolicy));
  const codingHosts = projectHosts.filter(host =>
    (!host.serviceRole || host.serviceRole === 'runner' || host.serviceRole === 'coding'
      || (local && host.serviceRole === 'local'))
    && (!placement?.pinnedRunnerId || placement.pinnedRunnerId === host.clientId || placement.pinnedRunnerId === host.id));
  const badgeOn = (badge: ProviderAuthBadge, host: RemoteHost) =>
    badge.runnerId === host.clientId || badge.runnerId === host.id;
  const gitReason = (host: RemoteHost, coding: boolean) => {
    const probe = probes.find(item => item.runnerId === host.clientId || item.runnerId === host.id);
    return repositoryReason(probe, coding, now);
  };
  // isFresh reflects the last host refresh. The deadline also applies between refreshes.
  const capabilityReady = (host: RemoteHost, key: string) => host.capabilityHealth?.some(cap =>
    cap.key === key && cap.isFresh && Date.parse(cap.freshUntil) > now
    && cap.advertisedStatus === 'ready' && cap.healthState === 'healthy') ?? false;
  const codingCandidates = codingHosts.map((host): Candidate => {
    const codingBadges = badges.filter(badge => badgeOn(badge, host) && ['codex', 'claude'].includes(badge.provider)
      && (!requiredProviders.length || requiredProviders.includes(badge.provider)));
    const authenticated = codingBadges.filter(badge => providerBadgeReady(badge, now));
    const admission = (badge: ProviderAuthBadge) => host.pinnedCodingProviders?.find(fact => fact.provider === badge.provider);
    const provider = local ? authenticated[0] : authenticated.find(badge => {
      const fact = admission(badge);
      return fact?.readyUntil && !fact.refusal && Date.parse(fact.readyUntil) > now;
    });
    const missing = requirements.find(key => !capabilityReady(host, key));
    const firstBadge = authenticated[0] ?? codingBadges[0];
    const refusal = firstBadge && !local ? admission(firstBadge)?.refusal : undefined;
    return { host, provider, providerReason: missing ? `Project placement requires ${missing}.`
      : provider ? undefined
      : refusal ?? (authenticated.length ? 'Fresh Task Server provider readiness is required.'
        : 'A fresh coding provider probe is required.'),
      gitReason: local ? undefined : gitReason(host, true) };
  });
  const reviewRequired = !local && (status?.reviewProviders != null
    || status?.registration.deliveryPolicy === 'reviewed-publication');
  const reviewCandidates = projectHosts.filter(host => host.serviceRole === 'review').map((host): Candidate => {
    const missing = status?.reviewProviders?.filter(provider => !badges.some(badge =>
      badgeOn(badge, host) && badge.provider === provider && providerBadgeReady(badge, now)));
    return { host, gitReason: gitReason(host, false), providerReason: missing?.length ? `Fresh provider proof required for ${missing.join(', ')}.` : undefined };
  });
  const reviewsFor = (coding: Candidate) => reviewCandidates.filter(review => !status?.requireDifferentHostFailureDomain
    || !coding.host || (review.host?.capacityHostId ?? review.host?.id) !== (coding.host.capacityHostId ?? coding.host.id));
  const coding = (reviewRequired && codingCandidates.find(candidate => ready(candidate) && reviewsFor(candidate).some(ready)))
    || best(codingCandidates, 'No connected coding host matches this project.');
  const review = reviewRequired ? best(reviewsFor(coding), 'No connected review host matches this project.') : undefined;
  const reason = (role: string, candidate: Candidate, message?: string) => message
    ? [`${role}${candidate.host ? ' (' + (candidate.host.name || candidate.host.id) + ')' : ''}: ${message}`] : [];
  const gitReasons = local
    ? probes.some(probe => !repositoryReason(probe, true, now)) ? [] : ['Coding: A fresh local checkout proof is required.']
    : [...reason('Coding', coding, coding.gitReason), ...(review ? reason('Review', review, review.gitReason) : [])];
  const publishers = hosts.filter(host => host.serviceRole === 'integration'
    && capabilityReady(host, 'integration-executor'));
  const publisherReason = !local && status?.requiresIntegrationExecutor
    && !publishers.some(host => projectHosts.includes(host))
    ? publishers.length
      ? 'Grant an integration host access to this project in Execution hosts, under Project access.'
      : 'Start the integration host and check its connection to Task Server in Execution hosts.'
    : undefined;
  return { codingHosts, hostsReady: !!coding.host && (!reviewRequired || !!review?.host) && !publisherReason,
    publisherReason, provider: coding.provider,
    providerReasons: [...reason('Coding', coding, coding.providerReason),
      ...(review ? reason('Review', review, review.providerReason) : [])], gitReasons };
}
