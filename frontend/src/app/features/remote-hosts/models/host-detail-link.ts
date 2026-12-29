import type { PhysicalHostGroup } from './physical-host-group';

/** The disclosures of one host's detail pane. */
export type DetailSection =
  | 'identity'
  | 'connection'
  | 'capabilities'
  | 'credentials'
  | 'capacity'
  | 'projects'
  | 'work'
  | 'load';

/** What a `?host=` link opens in the detail pane. Every followed link is a new object. */
export interface HostDetailLink {
  /** Machine group id, or the role id when the link names a capability. */
  readonly hostId: string;
  readonly section: DetailSection | null;
  /** AGT-3840: the held capability a pickup hold or a held review linked to. */
  readonly capability: string | null;
}

/** The host link a hash carries; `key` changes with every part that opens something else. */
export interface HostLinkRequest extends HostDetailLink {
  readonly key: string;
}

export function hostLinkFromHash(hash: string): HostLinkRequest | null {
  const params = new URLSearchParams(hash.split('?')[1] ?? '');
  const hostId = params.get('host')?.replace(/^machine:/, '');
  if (!hostId) return null;
  const capability = params.get('capability');
  const section = linkedSection(params, capability);
  return { key: `${hostId}|${section ?? ''}|${capability ?? ''}`, hostId, section, capability };
}

function linkedSection(params: URLSearchParams, capability: string | null): DetailSection | null {
  if (capability) return 'capabilities';
  if (params.get('section') === 'credentials') return 'credentials';
  if (params.get('view') === 'telemetry') return 'load';
  return params.has('link') ? 'connection' : null;
}

/** Match the link's host or client id to a machine; null while that machine is not loaded. */
export function resolveHostLink(
  request: HostLinkRequest,
  groups: readonly PhysicalHostGroup[],
): HostDetailLink | null {
  const { hostId, section, capability } = request;
  const group = groups.find(item => item.id === hostId
    || item.roles.some(role => role.id === hostId || role.clientId === hostId));
  if (!group) return null;
  // A capability belongs to one role, so the link opens that role's row.
  const role = capability ? group.roles.find(item => item.id === hostId || item.clientId === hostId) : undefined;
  return { hostId: role?.id ?? group.id, section, capability };
}
