import type { RemoteHost, RemoteHostCapabilityHealth } from './remote-host.model';
import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

export interface HostReadiness {
  state: 'not-enrolled' | 'enrolled' | 'connected' | 'capability-ready';
  reason: string;
  action: string;
}

export function capabilityReady(capability: RemoteHostCapabilityHealth): boolean {
  return capability.isFresh && capability.advertisedStatus === 'ready'
    && capability.healthState === 'healthy';
}

/** A host role's observable progression; project eligibility also needs H2 origin proof. */
export function hostReadiness(host: RemoteHost, now: number): HostReadiness {
  // F4: a run host has no Task Server host identity; its deploy claims and reports are its connection.
  if (host.serviceRole === 'deploy') return host.status === 'online' ? {
    state: 'capability-ready', reason: 'The run host claimed or reported within the last two minutes.',
    action: 'Name its id as the targetHostId of each environment it serves.',
  } : {
    state: 'enrolled', reason: host.lastHeartbeatAt
      ? 'The run host has not claimed or reported for over two minutes.'
      : 'The run host is enrolled but has not claimed yet.',
    action: 'Start agent-runner-deploy.service on the host and check its journal.',
  };
  if (!host.runnerInstanceId || !host.capacityHostId) return {
    state: 'not-enrolled', reason: 'No Task Server host identity and daemon instance reported.',
    action: 'Enrol this host and wait for its first capability advertisement.',
  };
  if (host.status === 'offline' || host.status === 'retired' || !host.lastHeartbeatAt
      || !Number.isFinite(Date.parse(host.lastHeartbeatAt))
      || now - Date.parse(host.lastHeartbeatAt) > 90_000) return {
    state: 'enrolled', reason: 'The enrolled daemon has no fresh connection.',
    action: 'Restore its Task Server route and refresh the host.',
  };
  const capabilities = host.capabilityHealth ?? [];
  const credentialAccess = capabilities.find(item => item.key === 'repository:credential-access');
  if ((host.serviceRole === 'coding' || host.serviceRole === 'review')
      && credentialAccess?.isFresh && credentialAccess.advertisedStatus === 'unavailable') return {
    state: 'connected',
    reason: credentialAccess.detail || 'The runner credential lacks the repository access this role needs.',
    action: 'Install a credential with the repository access this role needs and refresh the host.',
  };
  if (host.hostAdmission?.admissionState !== 'open') return {
    state: 'connected', reason: `Host admission is ${host.hostAdmission?.admissionState ?? 'unreported'}.`,
    action: 'Inspect the drain or admission reason before resuming claims.',
  };
  const role = host.serviceRole === 'review' ? 'review' : 'coding';
  // Review executors read candidate code; only coding executors publish task branches.
  const needed = role === 'review' ? ['executor:review'] : ['executor:coding', 'git:push'];
  for (const key of needed) {
    const capability = capabilities.find(item => item.key === key);
    if (!capability || !capabilityReady(capability)) return {
      state: 'connected',
      reason: capability && !capability.isFresh
        ? `${key} advertisement is stale.`
        : capability?.reason || capability?.detail || `${key} is missing.`,
      action: key === 'git:push'
        ? 'Restore push access to task branches on this coding host, then refresh its capability detail.'
        : `Refresh ${key} on this host and inspect its capability detail.`,
    };
  }
  const provider = capabilities.filter(item => item.key.startsWith('provider-auth:'));
  if (!provider.some(capabilityReady)) return {
    state: 'connected', reason: provider[0]?.reason || provider[0]?.detail || 'No fresh provider authentication.',
    action: 'Sign in to a provider as the runner service user, then refresh capabilities.',
  };
  if ((host.roleMaxParallelism ?? host.effectiveMaxParallelism ?? 0) < 1) return {
    state: 'connected', reason: 'No role slot budget is reported.',
    action: 'Set a measured coding or review budget and restart the role daemon.',
  };
  return {
    state: 'capability-ready', reason: role === 'review'
      ? 'Fresh review and provider capabilities with an open budget.'
      : 'Fresh coding, task-branch push and provider capabilities with an open budget.',
    action: 'Check the registered project origin proof before assigning work.',
  };
}

/** Readiness on the shared status indicator: only a capability-ready host succeeds. */
export function hostReadinessTone(state: HostReadiness['state']): StatusTone {
  if (state === 'capability-ready') return 'success';
  return state === 'not-enrolled' ? 'neutral' : 'warning';
}
