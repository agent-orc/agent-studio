interface ApiLatencyRoute {
  method: string;
  route: string;
  p50Ms: number;
  p95Ms: number;
  maxMs: number;
  count: number;
}

interface ApiLatencyWarning {
  method: string;
  route: string;
  thresholdMs: number;
  minimumCount: number;
  status: 'ok' | 'warning';
  raisedAtUtc: string | null;
}

/** `GET /api/diagnostics/api-latency`. */
export interface ApiLatencySnapshot {
  asOfUtc: string;
  checkedAtUtc: string | null;
  lastHour: ApiLatencyRoute[];
  last24Hours: ApiLatencyRoute[];
  warnings: ApiLatencyWarning[];
}
