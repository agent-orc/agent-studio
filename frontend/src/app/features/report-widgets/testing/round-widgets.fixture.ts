import type { Chart, ChartOf, Judgement, RoundBoardMember, RoundWidget } from '../models/round-widget';

/** Invented figures for tests: every form once, with ordinary data. */
const DAYS = ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'];
const points = (values: readonly number[], labels: readonly string[] = DAYS, from = 0) =>
  values.map((value, index) => ({ label: labels[index + from] ?? `Day ${index + from + 1}`, value }));
const runs = (text: string) => [...text].map(run => run === '1');

export const CHARTS: { readonly [Form in Chart['form']]: ChartOf<Form> } = {
  columns: {
    form: 'columns', unit: 'cards', goal: { label: 'Goal', value: 12 }, groups: ['This week', 'Before'],
    points: ['16', '17', '18', '19', '20', '21', '22', '23', '24'].map((label, index) =>
      ({ label, value: [9, 14, 7, 11, 16, 4, 2, 13, 12][index], highlighted: index > 6 })),
  },
  line: {
    form: 'line', unit: '%', min: 0, max: 100, points: points([12, 24, 39, 51]), expected: points([66, 74, 82], DAYS, 4),
    before: [15, 31, 44, 63, 78, 86, 94], goal: { label: 'Limit', value: 90 },
  },
  bars: {
    form: 'bars', unit: 'h', rows: [
      { label: 'Coding', value: 14.5, highlighted: true }, { label: 'Automatic review', value: 9 }, { label: 'Waiting', value: 6.2 }, { label: 'Integration', value: 1.4 },
    ],
  },
  meter: {
    form: 'meter', limit: 90, markLabel: 'Last night',
    rows: [{ label: 'Disk', value: 71, mark: 58 }, { label: 'Memory', value: 46, mark: 44 }, { label: 'Backup disk', value: 83, mark: 83 }],
  },
  grid: { form: 'grid', all: 250, open: 5, goodLabel: 'Green', openLabel: 'Unstable' },
  runs: {
    form: 'runs', rows: [
      { label: 'Lane order on the board', runs: runs('11011110110111') }, { label: 'Deploy window', runs: runs('11111111011111') },
      { label: 'Session restart', runs: runs('11111011111110') },
    ],
  },
  parts: {
    form: 'parts', parts: [
      { label: 'Done', value: 12, tone: 'good' }, { label: 'In progress', value: 5, tone: 'data' },
      { label: 'Needs an answer', value: 2, tone: 'watch' }, { label: 'Not started', value: 6, tone: 'quiet' },
    ],
  },
  deadlines: {
    form: 'deadlines', fromUtc: '2026-12-28T06:00:00Z', toUtc: '2026-12-28T20:00:00Z', after: 'Tomorrow: 2 more',
    points: [
      { atUtc: '2026-12-28T11:00:00Z', label: 'Certificate', words: 'expires today' }, { atUtc: '2026-12-28T15:30:00Z', label: 'Release notes', words: 'waits for the text' },
      { atUtc: '2026-12-28T16:15:00Z', label: 'Backup test', words: 'planned' },
    ],
  },
  list: {
    form: 'list', rows: [
      { label: 'Backups', words: '4 of 4 fresh', tone: 'good' }, { label: 'Certificates', words: '1 ends in 9 days', tone: 'watch' },
      { label: 'Sign-in', words: '3 failures', tone: 'worse' }, { label: 'Hosts', words: '6 online', tone: 'same' },
    ],
  },
};

const FACTS: Readonly<Record<Chart['form'], readonly [name: string, value: string, words: string, compare: string, judgement: Judgement, caption?: string]>> = {
  columns: ['Finished cards', '12', 'cards finished yesterday', '1 fewer than the day before', 'watch', 'The last nine days'],
  line: ['Weekly quota', '51 %', 'of the week used', '12 points below last week', 'good', 'Expected on Sunday: 82 %'],
  bars: ['Where the time goes', '31 h', 'from start to delivery', '4 h more than last week', 'worse'],
  meter: ['Space on the host', '83 %', 'on the fullest disk', 'as last night', 'same'],
  grid: ['Unstable tests', '5', 'tests are unstable', '2 fewer than yesterday', 'good', '250 tests, 5 unstable'],
  runs: ['Tests that change their result', '3', 'tests failed and passed again', '1 more than yesterday', 'worse'],
  parts: ['Goal of the week', '12', 'of 25 steps done', '3 more than yesterday', 'good'],
  deadlines: ['Deadlines today', '3', 'deadlines today', 'next one at noon', 'watch'],
  list: ['Security round', '1', 'point needs a look', 'as yesterday', 'same'],
};

export function widgetOf(chart: Chart, changes: Partial<RoundWidget> = {}): RoundWidget {
  const [name, value, words, compare, judgement, caption] = FACTS[chart.form];
  return {
    id: chart.form, name, sentence: `${value} ${words}, ${compare}`, ...(caption ? { caption } : {}),
    source: { label: 'Board', route: '/projects/example/board' },
    headline: { value, words, compare, judgement }, chart, asOfUtc: '2026-12-28T08:10:00Z', state: 'ready', ...changes,
  };
}

const widgets = Object.values(CHARTS).map(chart => widgetOf(chart));

export const ROUND_MEMBER: RoundBoardMember = {
  roleId: 'quality', instanceId: null, key: widgets.slice(0, 3).map(widget => widget.headline),
  comparison: { columns: ['Today', 'Yesterday', 'Last week'], rows: [] },
  widgets, overview: 'grid', report: widgets.map(widget => widget.id),
};

/** Data that breaks a careless drawing: one point, only zeros, and long names with large figures. */
const ONE: readonly Chart[] = [
  { form: 'columns', unit: 'cards', points: points([4]), goal: { label: 'Goal', value: 4 } },
  { form: 'line', unit: '%', min: 0, max: 100, points: points([40]) },
  { form: 'bars', unit: 'h', rows: points([3]) },
  { form: 'meter', limit: 90, markLabel: 'Last night', rows: [{ label: 'Disk', value: 40, mark: 40 }] },
  { form: 'grid', all: 1, open: 1, goodLabel: 'Green', openLabel: 'Unstable' },
  { form: 'runs', rows: [{ label: 'Only test', runs: [false] }] },
  { form: 'parts', parts: [{ label: 'Done', value: 1, tone: 'good' }] },
  { ...CHARTS.deadlines, points: CHARTS.deadlines.points.slice(0, 1), after: undefined },
  { form: 'list', rows: CHARTS.list.rows.slice(0, 1) },
];
const ZERO: readonly Chart[] = [
  { form: 'columns', unit: 'cards', points: points([0, 0, 0]), goal: { label: 'Goal', value: 0 } },
  { form: 'line', unit: '%', min: 0, max: 0, points: points([0, 0, 0]) },
  { form: 'bars', unit: 'h', rows: points([0, 0]) },
  { form: 'meter', limit: 90, markLabel: 'Last night', rows: [{ label: 'Disk', value: 0, mark: 0 }] },
  { form: 'grid', all: 40, open: 0, goodLabel: 'Green', openLabel: 'Unstable' },
  { form: 'runs', rows: [{ label: 'Calm test', runs: runs('11111') }] },
  { form: 'parts', parts: [{ label: 'Done', value: 0, tone: 'good' }, { label: 'Open', value: 0, tone: 'quiet' }] },
  { ...CHARTS.deadlines, toUtc: CHARTS.deadlines.fromUtc },
  { form: 'list', rows: [{ label: 'Hosts', words: '0 online', tone: 'same' }] },
];
const LARGEST: readonly Chart[] = [
  { form: 'columns', unit: 'tokens', goal: { label: 'Limit', value: 1_250_000 },
    points: Array.from({ length: 30 }, (_, index) => ({ label: `${index + 1} Dec`, value: 1_250_000 - index * 1000, highlighted: index > 24 })) },
  { form: 'line', unit: 'tokens', min: 0, max: 1000, points: points(Array.from({ length: 28 }, (_, index) => index * 90_000)),
    expected: [{ label: 'Day 29', value: 2_520_000 }], before: Array.from({ length: 29 }, (_, index) => index * 80_000), goal: { label: 'Limit', value: 2_430_000 } },
  { form: 'bars', unit: 'tokens', rows: [{ label: 'A very long name of a step in the pipeline', value: 1_250_000, highlighted: true }, { label: 'Short', value: 1 }] },
  { form: 'meter', limit: 90, markLabel: 'Last night', rows: [{ label: 'Disk', value: 100, mark: 100 }, { label: 'Memory', value: 140, mark: 0 }] },
  { form: 'grid', all: 6200, open: 3, goodLabel: 'Green', openLabel: 'Unstable' },
  { form: 'runs', rows: [{ label: 'A very long name of a test that changes its result', runs: runs('110'.repeat(30)) }, { label: 'Short', runs: runs('0'.repeat(12)) }] },
  { form: 'parts', parts: [{ label: 'Done', value: 9999, tone: 'good' }, { label: 'Needs an answer', value: 1, tone: 'watch' }] },
  { ...CHARTS.deadlines, after: 'The day after tomorrow: the yearly certificate and four more deadlines',
    points: Array.from({ length: 12 }, (_, index) => ({ atUtc: `2026-12-28T${String(index + 8).padStart(2, '0')}:00:00Z`, label: `Deadline ${index + 1}`, words: 'planned' })) },
  { form: 'list', rows: Array.from({ length: 9 }, (_, index) => ({ label: `A long name of check ${index + 1}`, words: '1,250,000 records checked', tone: 'good' })) },
];

export const EDGE_CASES = { one: ONE, zero: ZERO, largest: LARGEST } as const;

export function notMeasured(chart: Chart, id = `${chart.form}-not-measured`): RoundWidget {
  return widgetOf(chart, { id, state: 'not-measured', chart: null, reason: 'The nightly run has not finished.' });
}
