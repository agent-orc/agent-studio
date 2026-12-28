/** `GET /api/projects/{project}/deploy/quick-changes/figure` (AGT-5585). */
export interface QuickChangeFigureView {
  goal: number;
  holdLine: number;
  /** Null until Studio counted the changes for the first time after its start. */
  rate: { percent: number; changes: number; faults: number; estimate: boolean } | null;
  lastFullCheckAtUtc: string | null;
  /** Empty while quick changes are off and none is open. */
  targets: QuickChangeTargetFigure[];
}

export interface QuickChangeTargetFigure {
  target: string;
  name: string;
  percent: number | null;
  open: number;
  waiting: number;
}

export function isQuickChangeFigureView(value: unknown): value is QuickChangeFigureView {
  return !!value && typeof value === 'object' && Array.isArray((value as { targets?: unknown }).targets);
}
