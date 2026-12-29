import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { GridColumn } from '../../../../components/data-grid';

export interface Page<T> { items: T[]; total: number; page: number; pageSize: number }
interface Stage { name: string; durationMs: number | null }
export interface Check {
  runId: string; commit: string | null; trigger: string; startedAtUtc: string; finishedAtUtc: string;
  finished: boolean; stages: Stage[];
}
export interface Summary { check: Check; total: number; redCount: number; suiteCount: number; missingSuites: number }
export interface Suite { measuredMs?: number | null; suite: string; status: string; total: number; failed: number; passed: number; skipped: number }
export interface TestCase { testId: number; suite: string; className: string; name: string }
interface Failure extends TestCase { message: string | null; durationMs: number | null }
export interface Finding extends TestCase {
  test: string; message: string | null; redCount: number; recent: string[]; lastRed: string;
  takenBy: string | null; cause: string | null; card: string | null; cardTitle: string | null;
  mutedUntil: string | null; judgment: string; open: boolean; runId: string;
}
export interface Findings { items: Finding[]; suites: string[]; canWrite: boolean; canMute: boolean }
export interface Detail {
  check: Check; suites: Page<Suite>; redTests: Page<Failure>; stageCount: number; stagePage: number;
}
export interface Statistics extends TestCase { totalMs: number; typicalMs: number | null; redCount: number }
export interface Observation {
  outcome: string; runId: string; finishedAtUtc: string; durationMs: number | null; message: string | null;
}
export interface Card { key: string; title: string }

export function duration(ms: number | null): string {
  if (ms == null) return 'Unknown';
  if (ms < 1000) return Math.round(ms) + ' ms';
  if (ms < 60000) return +(ms / 1000).toFixed(1) + ' s';
  const seconds = Math.round(ms / 1000);
  return Math.floor(seconds / 60) + ' min ' + seconds % 60 + ' s';
}

export function elapsed(check: Check): number {
  return Math.max(0, Date.parse(check.finishedAtUtc) - Date.parse(check.startedAtUtc));
}

export function verdict(row: Summary): { label: string; tone: StatusTone } {
  if (!row.check.finished) return { label: 'Interrupted', tone: 'neutral' };
  if (row.redCount > 0) return { label: row.redCount + ' red', tone: 'warning' };
  if (row.missingSuites || !row.total) return { label: 'Incomplete results', tone: 'neutral' };
  return { label: 'Passed', tone: 'success' };
}

export function describe(row: Summary): string {
  const count = row.total.toLocaleString('en-US') + (row.total === 1 ? ' test' : ' tests');
  const result = !row.check.finished ? 'was interrupted' : row.missingSuites || !row.total ? 'has incomplete results' : 'passed';
  const phrase = row.redCount && row.check.finished
    ? row.redCount.toLocaleString('en-US') + ' of ' + count + ' went red'
    : 'The full check ' + result + ' across ' + count;
  return phrase + ' in ' + duration(elapsed(row.check))
    + (row.check.commit ? ' on ' + row.check.commit.slice(0, 8) : ' with no recorded commit') + '.';
}

export const suiteColumns: GridColumn[] = [
  { key: 'suite', header: 'Suite', role: 'identity', width: '34%' },
  { key: 'total', header: 'Tests', role: 'meta', numeric: true, width: '19%' },
  { key: 'failed', header: 'Red', role: 'meta', numeric: true },
  { key: 'duration', header: 'Duration', role: 'meta', numeric: true, width: '32%' },
];
export const findingColumns: GridColumn[] = [
  { key: 'test', header: 'Finding', role: 'identity', width: '50%' },
  { key: 'card', header: 'Card', role: 'summary' },
  { key: 'owner', header: 'Who takes it', role: 'meta' },
];
export const testColumns: GridColumn[] = [
  { key: 'name', header: 'Test', role: 'identity', subKey: 'className', width: '34%' },
  { key: 'suite', header: 'Suite', role: 'summary', width: '22%' },
  { key: 'totalMs', header: 'Total time', role: 'meta', numeric: true },
  { key: 'typicalMs', header: 'Typical time', role: 'meta', numeric: true },
  { key: 'redCount', header: 'Red', role: 'meta', numeric: true, width: '12%' },
];
