/** What a card tested (AGT-5863), `GET /api/tasks/{id}/tests`. */
export interface CardTestsView {
  delivery: 'ready' | 'none' | 'unavailable';
  headSha: string | null;
  totals: CardTestTotals;
  files: CardTestFile[];
  rounds: CardTestRound[];
  develop: CardDevelopCheck;
  coverage: CardTestCoverage;
}

/** Each sum equals the rows of the same response. */
interface CardTestTotals {
  newTests: number;
  filesWithNewTests: number;
  tests: number;
  testFiles: number;
  coveredLines: number;
  lines: number;
}

export type CardTestKind = 'server' | 'interface' | 'browser' | 'scripts';

export interface CardTestFile {
  path: string;
  kind: CardTestKind;
  state: 'ready' | 'deleted' | 'too-large' | 'changes-too-large';
  /** Null when the number of new tests is unknown, see `state`. */
  newTests: number | null;
  tests: CardTest[];
}

export interface CardTest { name: string; line: number; isNew: boolean }

export type CardCheckResult = 'passed' | 'red-elsewhere' | 'test-failed' | 'could-not-run';

export interface CardFailedCheck {
  /** The failed test, or the command when it named no test. */
  name: string;
  command: string;
  repeat: 'passed' | 'failed' | 'not-repeated' | 'unknown';
}

/** The values one row of the checks table shows; null is shown as a missing value. */
export interface CardCheck {
  result: CardCheckResult | null;
  passed: number | null;
  failed: number | null;
  machine: string | null;
  durationSeconds: number | null;
  finishedAt: string | null;
  failedChecks: CardFailedCheck[];
}

export interface CardTestRound extends CardCheck { number: number; attemptId: string }

export interface CardDevelopCheck extends CardCheck {
  state: 'not-integrated' | 'waiting' | 'checked';
  branch: string;
  repairCard: string | null;
  tipSha: string | null;
}

interface CardTestCoverage {
  measured: boolean;
  commit: string | null;
  measuredAt: string | null;
  olderThanChange: boolean;
  files: CardFileCoverage[];
}

interface CardFileCoverage {
  path: string;
  coveredLines: number;
  lines: number;
  coveredBranches: number;
  branches: number;
}
