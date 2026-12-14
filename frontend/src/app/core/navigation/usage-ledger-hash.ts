import { LEDGER_SCOPE_KEYS, kvValueOf, routeSegmentOf } from './url-hash.util';

/**
 * Hash codec of the workspace token ledger scope (frontend layering F03).
 * Workspace settings read the scope from the URL and usage surfaces write it,
 * so the codec sits below both; usage formatting stays in usage-cockpit.
 */
export type UsageLedgerRange = 'today' | 'week';

export interface UsageLedgerScope {
  workspaceId: string;
  range: UsageLedgerRange;
  /** Local-calendar boundary as a UTC instant, inclusive. */
  fromUtc: string;
  /** Local-calendar boundary as a UTC instant, exclusive. */
  toUtc: string;
  /** `null` for the whole workspace; `unattributed` for the unattributed bucket. */
  projectId?: string | null;
  /** Workspace IANA zone the range was computed in. */
  timeZone?: string | null;
}

/**
 * Hash link into the workspace token ledger of workspace settings. Key-value
 * segments preserve the workspace and the local-calendar range as UTC
 * instants. The ledger is workspace-wide, so the link always lands on the
 * workspace page and the settings rail highlights that page (AGT-3794-F14).
 */
export function ledgerHref(scope: UsageLedgerScope): string {
  const segments = [
    `/workspace/settings/tokens`,
    `${LEDGER_SCOPE_KEYS.workspace}=${encodeURIComponent(scope.workspaceId)}`,
    `${LEDGER_SCOPE_KEYS.range}=${scope.range}`,
    `${LEDGER_SCOPE_KEYS.from}=${encodeURIComponent(scope.fromUtc)}`,
    `${LEDGER_SCOPE_KEYS.to}=${encodeURIComponent(scope.toUtc)}`,
  ];
  if (scope.timeZone) segments.push(`${LEDGER_SCOPE_KEYS.zone}=${encodeURIComponent(scope.timeZone)}`);
  if (scope.projectId) segments.push(`${LEDGER_SCOPE_KEYS.project}=${encodeURIComponent(scope.projectId)}`);
  return `#${segments.join('&')}`;
}

/** Reads a ledger scope from a hash; `null` unless workspace, range and both boundaries are present. */
export function ledgerScopeFromHash(hash: string): UsageLedgerScope | null {
  if (!routeSegmentOf(hash)?.startsWith('/workspace/settings/tokens')) return null;
  const read = (key: string): string | null => {
    const encoded = kvValueOf(hash, key);
    if (encoded == null) return null;
    try { return decodeURIComponent(encoded); } catch { return null; }
  };
  const workspaceId = read(LEDGER_SCOPE_KEYS.workspace);
  const range = read(LEDGER_SCOPE_KEYS.range);
  const fromUtc = read(LEDGER_SCOPE_KEYS.from);
  const toUtc = read(LEDGER_SCOPE_KEYS.to);
  if (!workspaceId || (range !== 'today' && range !== 'week') || !fromUtc || !toUtc) return null;
  if (!Number.isFinite(Date.parse(fromUtc)) || !Number.isFinite(Date.parse(toUtc))) return null;
  return {
    workspaceId, range, fromUtc, toUtc,
    projectId: read(LEDGER_SCOPE_KEYS.project),
    timeZone: read(LEDGER_SCOPE_KEYS.zone),
  };
}
