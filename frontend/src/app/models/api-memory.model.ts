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
}
