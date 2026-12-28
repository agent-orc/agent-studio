/** Answer of `GET /api/diagnostics/page-speed` (`PageSpeedModels.cs`). */
export interface PageSpeedResponse {
  readonly setUp: boolean;
  /** Null until a first deploy was measured. */
  readonly deploy: PageSpeedDeploy | null;
  readonly measuredAtUtc: string | null;
  readonly notice: string | null;
  readonly pages: readonly PageSpeedRow[];
}

interface PageSpeedDeploy {
  readonly id: string;
  readonly version: string | null;
}

export type PageSpeedState = 'within' | 'over' | 'not-measured';
export type PageSpeedMetricId = 'readable' | 'idle-main-thread' | 'data';

export interface PageSpeedMetric {
  readonly id: PageSpeedMetricId;
  readonly unit: string;
  readonly value: number | null;
  readonly limit: number;
  /** Difference to the last earlier deploy that measured the page. */
  readonly change: number | null;
  readonly over: boolean;
}

export interface PageSpeedRow {
  readonly id: string;
  readonly title: string;
  readonly state: PageSpeedState;
  readonly reason: string | null;
  readonly metrics: readonly PageSpeedMetric[];
}

const number = (value: number) => value.toLocaleString('en-US', { maximumFractionDigits: 2 });

export function pageSpeedValue(value: number, unit: string): string {
  return `${number(value)} ${unit}`;
}

/** The change since the last deploy with its sign; a difference that rounds to zero is no change. */
export function pageSpeedChange(metric: PageSpeedMetric): string {
  if (metric.change === null) return 'First value';
  const size = number(Math.abs(metric.change));
  if (size === '0') return 'No change';
  return `${metric.change > 0 ? '+' : '−'}${size} ${metric.unit}`;
}
