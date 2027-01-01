import type { QuickChangeFigureView } from '../state/quick-change-figure.model';

/** Three open changes in Beta, measured from 640 changes. */
export function quickChangeFigureFixture(change: Partial<QuickChangeFigureView> = {}): QuickChangeFigureView {
  return {
    goal: 95, holdLine: 90, rate: { percent: 0.9, changes: 640, faults: 6, estimate: false },
    lastFullCheckAtUtc: '2026-10-19T08:15:00Z',
    targets: [{ target: 'beta', name: 'Beta', percent: 97, open: 3, waiting: 0 }], ...change,
  };
}

/** Too few changes to measure, and one change waits for the full check. */
export function quickChangeEstimateFixture(): QuickChangeFigureView {
  return quickChangeFigureFixture({
    rate: { percent: 2, changes: 48, faults: 1, estimate: true },
    targets: [{ target: 'beta', name: 'Beta', percent: 90, open: 5, waiting: 1 }],
  });
}

/** The stored test runs cover less than the 60 days. */
export function quickChangeShortPeriodFixture(): QuickChangeFigureView {
  return quickChangeFigureFixture({ rate: { percent: 1, changes: 300, faults: 3, estimate: false, coveredDays: 23 } });
}

/** Too few changes to measure in the short period the stored test runs cover: 0.98 to the power of 3 is 94 %. */
export function quickChangeShortEstimateFixture(): QuickChangeFigureView {
  return quickChangeFigureFixture({
    rate: { percent: 2, changes: 48, faults: 1, estimate: true, coveredDays: 12 },
    targets: [{ target: 'beta', name: 'Beta', percent: 94, open: 3, waiting: 0 }],
  });
}
