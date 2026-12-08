/** One long-lived memory owner named at a threshold crossing (AGT-4744). */
export interface ApiMemoryConsumer {
  owner: string;
  field: string;
  items: number;
  estimatedBytes: number;
}

/** The reading at which the API passed its warning or critical share. */
export interface ApiMemoryCrossing {
  detectedAtUtc: string;
  level: 'warning' | 'critical';
  usedBytes: number;
  limitBytes: number;
  percent: number;
  gcHeapBytes: number;
  topConsumers: ApiMemoryConsumer[];
}

/** Directories one file watcher owner covers (AGT-4800). */
export interface ApiFileWatchOwner {
  owner: string;
  watchers: number;
  watchedDirectories: number;
  excludedSubtrees: number;
}

/** Directories the API's file watchers cover; each is a kernel watch on Linux. */
export interface ApiFileWatchSummary {
  watchers: number;
  watchedDirectories: number;
  excludedSubtrees: number;
  owners: ApiFileWatchOwner[];
}

/** `GET /api/diagnostics/api-memory`. */
export interface ApiMemorySnapshot {
  status: 'ok' | 'warning' | 'critical';
  checkedAtUtc: string;
  startedAtUtc: string;
  intervalSeconds: number;
  warningPercent: number;
  criticalPercent: number;
  usedBytes: number;
  limitBytes: number;
  limitSource: string;
  percent: number;
  gcHeapBytes: number;
  gcCommittedBytes: number;
  containerUsedBytes: number | null;
  peakBytes: number;
  peakAtUtc: string | null;
  startupPeakBytes: number;
  startupWindowMinutes: number;
  lastCrossing: ApiMemoryCrossing | null;
  /** Absent on an API older than AGT-4800. */
  fileWatches?: ApiFileWatchSummary;
}
