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
  /** Absent on a host older than AGT-4798. */
  caches?: ApiMemoryCaches;
}
