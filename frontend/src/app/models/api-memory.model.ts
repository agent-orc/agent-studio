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

/** A sustained allocation churn warning (AGT-4797): five-minute averages and the limits they passed. */
export interface ApiMemoryChurnCrossing {
  detectedAtUtc: string;
  allocationBytesPerSecond: number;
  gen2PerMinute: number;
  gcPausePercent: number;
  windowSeconds: number;
  reasons: ('allocation' | 'gen2')[];
  gcHeapBytes: number;
  gcCommittedBytes: number;
}

/** One byte-budgeted API cache (AGT-4798). */
export interface ApiCacheReading {
  name: string;
  owner: string;
  entries: number;
  estimatedBytes: number;
  budgetBytes: number;
  estimateMethod: string;
}

/** The byte-budgeted caches and the sums over them. */
export interface ApiMemoryCaches {
  estimatedBytes: number;
  budgetBytes: number;
  items: ApiCacheReading[];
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

/**
 * One bounded in-memory cache with its size and limit (AGT-4799). A null
 * limit means the cache is not bounded on that axis; `onMiss` names where an
 * evicted entry is read again.
 */
export interface ApiMemoryBoundedCache {
  owner: string;
  cache: string;
  entries: number;
  estimatedBytes: number;
  limitBytes: number | null;
  limitEntries: number | null;
  onMiss: string;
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
  /** AGT-4797: allocation churn, averaged over the churn window; absent on older hosts. */
  churnStatus?: 'ok' | 'warning';
  allocationBytesPerSecond?: number | null;
  gen2PerMinute?: number | null;
  gcPausePercent?: number | null;
  churnWindowSeconds?: number;
  churnWindowMinutes?: number;
  allocationWarningBytesPerSecond?: number;
  gen2WarningIntervalSeconds?: number;
  lastChurnCrossing?: ApiMemoryChurnCrossing | null;
  /** Absent on a host older than AGT-4798. */
  caches?: ApiMemoryCaches;
  /** Absent on hosts older than AGT-4799. */
  boundedCaches?: ApiMemoryBoundedCache[];
  /** Absent on an API older than AGT-4800. */
  fileWatches?: ApiFileWatchSummary;
}
