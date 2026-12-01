import type { RemoteHost } from './remote-host.model';

/** Empty means the location can accept coding work. */
export function codingLocationUnavailableReason(host: RemoteHost, localCodingAdmitted: boolean): string {
  if (host.role === 'local') return localCodingAdmitted ? '' : 'Local coding is disabled';
  if (host.role === 'remote' && host.serviceRole !== 'coding') {
    return host.serviceRole === 'review' ? 'Review-only runner' : 'Coding role not confirmed';
  }
  if (host.status === 'retired') return 'Retired';
  if (host.status === 'offline') return 'Offline';
  if (host.status === 'draining') return 'Draining';
  return '';
}

/** Host classes the server accepts as `class:<name>` execution locations. */
export const HOST_CLASS_LOCATIONS = [
  { id: 'class:linux', label: 'Any Linux host', capability: 'platform:linux' },
] as const;

export function isHostClassLocation(location: string | null | undefined): boolean {
  return !!location && location.toLowerCase().startsWith('class:');
}

/**
 * A connected coding host qualifies for a class location when it accepts coding
 * work and advertises the class platform capability freshly, the same
 * capability the lease boundary checks (AGT-4664).
 */
export function qualifiesForHostClass(host: RemoteHost, location: string): boolean {
  if (host.role !== 'remote' || codingLocationUnavailableReason(host, false)) return false;
  const capability = `platform:${location.slice('class:'.length).toLowerCase()}`;
  if (host.capabilityHealth?.length)
    return host.capabilityHealth.some(entry => entry.key === capability && entry.isFresh);
  return host.capabilities.some(entry => entry === capability || entry.startsWith(capability + ' '));
}
