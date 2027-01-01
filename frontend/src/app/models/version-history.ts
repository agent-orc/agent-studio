export interface VersionHistoryEntry<TChange> {
  version: string | null;
  number: number | null;
  atUtc: string | null;
  change: TChange | null;
}

export interface VersionHistory<TChange> {
  kind: string;
  id: string;
  current: string | null;
  entries: VersionHistoryEntry<TChange>[];
}

export function versionHistoryUrl(kind: string, id: string): string {
  return `/api/versions/history/${encodeURIComponent(kind)}/${id.split('/').map(encodeURIComponent).join('/')}`;
}
