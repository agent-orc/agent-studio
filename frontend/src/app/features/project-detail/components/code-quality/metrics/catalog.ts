import type { Coverage, Latest, Snapshot, SourceFile } from '../quality-data';

export const groups = [
  {
    name: 'Act on it',
    note: 'These point to files that later needed a repair, or decide about a single change.',
  },
  { name: 'Watch', note: 'They point there less clearly, or say where to look.' },
  {
    name: 'Background',
    note: 'Good to know. Among 100 pairs of files they are right little more often than a coin.',
  },
  { name: 'Clean up', note: 'Single places in the code. The number should fall or stay at zero.' },
  { name: 'Test volume', note: 'How much there is. More is not better by itself.' },
];
export const topics = [
  'All topics',
  'Change',
  'Size',
  'Complexity',
  'Coverage',
  'Dependencies',
  'Tests',
  'Error handling',
  'Warnings',
];
type Measure = keyof Omit<Snapshot, 'coverage'>;
type Rank = (file: SourceFile) => number | null;
export interface Metric {
  id: string;
  name: string;
  hint: string;
  topic: string;
  group: string;
  field?: Measure;
  rank?: Rank;
  score?: string;
  direction?: 'up' | 'down';
  percent?: boolean;
  value?: (s: Snapshot) => number | null;
}

export const percent = (v?: { covered: number; total: number }) =>
  v?.total && Number.isFinite(v.covered) ? (100 * v.covered) / v.total : null;
export const openCount = (v?: { covered: number; total: number }) =>
  v?.total && Number.isFinite(v.covered) ? v.total - v.covered : null;
export const ratio = (value: number, total: number) => (total ? value / total : null);
const hotspots = (f: SourceFile) =>
  f.branches > 80 && f.changes >= 5 ? f.branches * f.changes : 0;
const signals = [
  { metric: 'changes', label: 'Changes' },
  { metric: 'branches-times-changes', label: 'Branches × changes' },
  { metric: 'lines', label: 'Lines' },
  { metric: 'branches', label: 'Branches' },
  { metric: 'duplicate-lines', label: 'Duplicate lines' },
  { metric: 'branches-per-100-lines', label: 'Branches per 100 lines' },
  { metric: 'line-coverage', label: 'Line coverage' },
  { metric: 'changed-line-coverage', label: 'Coverage of changed lines' },
];
// Tied values split a pair. Count the pairs in rank order to avoid a quadratic file comparison.
function repairedScore(files: SourceFile[], read: (file: SourceFile) => number) {
  const values = files
    .map((file) => ({ value: read(file), repaired: file.repairs > 0 }))
    .sort((a, b) => a.value - b.value);
  if (values.some((entry) => !Number.isFinite(entry.value))) return null;
  let other = 0;
  let repaired = 0;
  let wins = 0;
  for (let i = 0; i < values.length; ) {
    const value = values[i].value;
    let hits = 0;
    let misses = 0;
    while (i < values.length && values[i].value === value) {
      if (values[i].repaired) hits++;
      else misses++;
      i++;
    }
    wins += hits * (other + misses / 2);
    repaired += hits;
    other += misses;
  }
  return ratio(100 * wins, repaired * other);
}

export function evidence(data: Latest, files: SourceFile[] = []) {
  const measured = [...data.pointsToTrouble];
  if (files.length && files.some((f) => f.repairs > 0) && files.some((f) => f.repairs === 0)) {
    const add = (metric: string, read: (file: SourceFile) => number) => {
      if (measured.some((m) => m.metric === metric)) return;
      const score = repairedScore(files, read);
      if (score !== null) measured.push({ metric, score });
    };
    add('duplicate-lines', (f) => f.duplicateLines);
    add('branches-per-100-lines', (f) => ratio(100 * f.branches, f.lines) ?? 0);
    if (files.every((f) => f.coverage?.lines?.total))
      add('line-coverage', (f) => 100 - percent(f.coverage?.lines)!);
    if (files.every((f) => f.coverage?.changedLines?.total))
      add('changed-line-coverage', (f) => 100 - percent(f.coverage?.changedLines)!);
  }
  const scores = measured
    .map((item) => ({
      ...item,
      label:
        signals.find((s) => s.metric === item.metric)?.label ?? item.metric.replaceAll('-', ' '),
    }))
    .sort((a, b) => b.score - a.score);
  const score = (metric: string) => scores.find((s) => s.metric === metric)?.score;
  const nearChance = (metric: string) => Math.abs((score(metric) ?? 100) - 50) <= 5;
  const statements: string[] = [];
  if (scores[0]?.metric === 'changes' && scores[0].score > 50 && scores[0].score > scores[1]?.score)
    statements.push('Change comes first.');
  if (nearChance('line-coverage')) statements.push('Coverage in percent says little.');
  if (nearChance('duplicate-lines') && nearChance('branches-per-100-lines'))
    statements.push('Duplicates and density stay in the background.');
  if ((score('changed-line-coverage') ?? 0) >= 80)
    statements.push('Changed lines decide a review.');
  return { scores, statements };
}

export const tests = [
  { key: 'lines', label: 'Lines run by a test' },
  { key: 'branches', label: 'Branches run by a test' },
  { key: 'methods', label: 'Methods run by a test' },
  { key: 'changedLines', label: 'Changed lines run by a test' },
] as const;
export function coverage(data: Latest, revision: 'commit' | 'base' = 'commit'): Coverage {
  // Missing counts do not contribute zeros. Only combine complete part measurements.
  const aggregate = revision === 'commit' ? data.coverage : undefined;
  const result: Coverage = { ...aggregate };
  for (const { key } of tests) {
    if (result[key]) continue;
    const counts = data.parts.map((p) => p[revision]?.coverage?.[key]);
    if (counts.length && counts.every((c) => c != null))
      result[key] = counts.reduce(
        (sum, c) => ({ total: sum.total + c.total, covered: sum.covered + c.covered }),
        { total: 0, covered: 0 },
      );
  }
  return result;
}

function section(group: string, metrics: Omit<Metric, 'group'>[]): Metric[] {
  return metrics.map((m) => ({ ...m, group }));
}
function count(
  field: Measure,
  name: string,
  topic: string,
  hint: string,
  rank?: Rank,
): Omit<Metric, 'group'> {
  return { id: field, name, topic, hint, field, rank, direction: 'down' };
}
const range = (field: Measure, name: string, topic: string, hint: string, rank?: Rank) => ({
  id: field,
  name,
  topic,
  hint,
  field,
  rank,
});

export const catalog: Metric[] = [
  ...section('Act on it', [
    {
      id: 'changes',
      name: 'Files changed 10 times or more',
      topic: 'Change',
      hint: 'At least ten changes in 60 days.',
      rank: (f) => (f.changes >= 10 ? f.changes : 0),
      score: 'changes',
      direction: 'down',
    },
    {
      id: 'hotspots',
      name: 'Hot spots',
      topic: 'Change',
      hint: 'More than 80 branches and at least five changes in 60 days.',
      rank: hotspots,
      score: 'branches-times-changes',
      direction: 'down',
    },
    {
      ...count(
        'filesOver500Lines',
        'Files longer than 500 lines',
        'Size',
        'Count product files past 500 lines.',
        (f) => (f.lines > 500 ? f.lines : 0),
      ),
      score: 'lines',
    },
    {
      ...count(
        'filesOver80Branches',
        'Files with more than 80 branches',
        'Complexity',
        'Count decisions across each file.',
        (f) => (f.branches > 80 ? f.branches : 0),
      ),
      score: 'branches',
    },
    {
      id: 'missedBranches',
      name: 'Branches no test runs',
      topic: 'Coverage',
      hint: 'Decisions with no recorded test hit.',
      value: (s) => openCount(s.coverage?.branches),
      rank: (f) => openCount(f.coverage?.branches) ?? 0,
      direction: 'down',
    },
    {
      id: 'changedLines',
      name: 'Coverage of changed lines',
      topic: 'Coverage',
      hint: 'Share of changed lines a test ran.',
      value: (s) => percent(s.coverage?.changedLines),
      percent: true,
      direction: 'up',
      score: 'changed-line-coverage',
      rank: (f) => percent(f.coverage?.changedLines),
    },
  ]),
  ...section('Watch', [
    {
      id: 'uses',
      name: 'Files that use 20 others or more',
      topic: 'Dependencies',
      hint: 'One file depends on at least 20 files.',
      rank: (f) => (f.uses.length >= 20 ? f.uses.length : 0),
      direction: 'down',
    },
    count(
      'methodsOver15Branches',
      'Methods with more than 15 branches',
      'Complexity',
      'One method contains more than 15 decisions.',
      (f) => (f.mostBranchesInMethod > 15 ? f.mostBranchesInMethod : 0),
    ),
    count(
      'methodsNestedDeeperThan4',
      'Methods nested deeper than four levels',
      'Complexity',
      'Control flow reaches a fifth level.',
      (f) => (f.deepestNesting > 4 ? f.deepestNesting : 0),
    ),
    {
      id: 'missedLines',
      name: 'Lines no test runs',
      topic: 'Coverage',
      hint: 'Executable lines with no test hit.',
      value: (s) => openCount(s.coverage?.lines),
      rank: (f) => openCount(f.coverage?.lines) ?? 0,
      direction: 'down',
    },
    {
      id: 'testedMethods',
      name: 'Methods a test runs',
      topic: 'Coverage',
      hint: 'Methods entered at least once.',
      value: (s) => s.coverage?.methods?.covered ?? null,
      direction: 'up',
      rank: (f) => f.coverage?.methods?.covered ?? 0,
    },
    count(
      'methodsOver60Lines',
      'Methods longer than 60 lines',
      'Size',
      'Count methods past 60 lines.',
      (f) => (f.longestMethodLines > 60 ? f.longestMethodLines : 0),
    ),
    count(
      'methodsWithMoreThan7Parameters',
      'Methods with more than seven parameters',
      'Complexity',
      'Each call takes at least eight arguments.',
    ),
    {
      id: 'untested',
      name: 'Files no test runs at all',
      topic: 'Coverage',
      hint: 'No executable line ran.',
      rank: (f) => (percent(f.coverage?.lines) === 0 ? f.lines : 0),
      direction: 'down',
    },
    {
      id: 'underHalf',
      name: 'Files covered less than half',
      topic: 'Coverage',
      hint: 'Tests miss more than half the lines.',
      rank: (f) =>
        (percent(f.coverage?.lines) ?? 100) < 50 ? (openCount(f.coverage?.lines) ?? 0) : 0,
      direction: 'down',
    },
    {
      id: 'unnamed',
      name: 'Files no test names',
      topic: 'Tests',
      hint: 'No test file refers to the file directly.',
      rank: (f) => (f.directTestCount === 0 ? f.lines : 0),
      direction: 'down',
    },
  ]),
  ...section('Background', [
    {
      id: 'lineCoverage',
      name: 'Line coverage',
      topic: 'Coverage',
      hint: 'Share of executable lines that ran.',
      value: (s) => percent(s.coverage?.lines),
      percent: true,
      direction: 'up',
      score: 'line-coverage',
      rank: (f) => percent(f.coverage?.lines) ?? 0,
    },
    {
      id: 'branchCoverage',
      name: 'Branch coverage',
      topic: 'Coverage',
      hint: 'Share of branches that ran.',
      value: (s) => percent(s.coverage?.branches),
      percent: true,
      direction: 'up',
      rank: (f) => percent(f.coverage?.branches) ?? 0,
    },
    {
      id: 'usedBy',
      name: 'Files that 15 others or more use',
      topic: 'Dependencies',
      hint: 'At least 15 files depend on each one.',
      rank: (f) => (f.usedByCount >= 15 ? f.usedByCount : 0),
      direction: 'down',
    },
    {
      id: 'density',
      name: 'Branches per 100 lines',
      topic: 'Complexity',
      hint: 'Decision count adjusted for code size.',
      value: (s) => ratio(100 * s.branches, s.productLines),
      rank: (f) => ratio(100 * f.branches, f.lines) ?? 0,
      score: 'branches-per-100-lines',
      direction: 'down',
    },
    {
      ...count(
        'duplicateLines',
        'Duplicate lines',
        'Size',
        'Repeated blocks span at least ten lines.',
        (f) => f.duplicateLines,
      ),
      score: 'duplicate-lines',
    },
    range(
      'productFiles',
      'Product files',
      'Size',
      'Source files outside the tests.',
      (f) => f.lines,
    ),
    range(
      'productLines',
      'Product lines',
      'Size',
      'Lines of product code outside the tests.',
      (f) => f.lines,
    ),
    range(
      'templateAndStyleLines',
      'Lines of templates and styles',
      'Size',
      'HTML and SCSS lines counted separately.',
    ),
    range(
      'medianLinesPerFile',
      'Lines in a typical file',
      'Size',
      'Median length of a product file.',
      (f) => f.lines,
    ),
    range(
      'maxLinesPerFile',
      'Longest file',
      'Size',
      'Lines in the largest product file.',
      (f) => f.lines,
    ),
    range('methods', 'Methods', 'Size', 'Methods defined in product code.'),
    range(
      'medianLinesPerMethod',
      'Lines in a typical method',
      'Size',
      'Median method length across files.',
    ),
    {
      id: 'comments',
      name: 'Comment lines per 100 lines',
      topic: 'Size',
      hint: 'Comment lines relative to product lines.',
      value: (s) => ratio(100 * s.commentLines, s.productLines),
    },
  ]),
  ...section('Clean up', [
    count('skippedTests', 'Skipped tests', 'Tests', 'Tests marked to skip.'),
    count('fixedWaits', 'Fixed waits in tests', 'Tests', 'Tests pause for a fixed time.'),
    count(
      'testFilesStartingAServer',
      'Test files that start a server',
      'Tests',
      'Test setup launches a server.',
    ),
    count(
      'testFilesWithoutVisibleCheck',
      'Test files without a visible check',
      'Tests',
      'No assertion is visible in the file.',
    ),
    count(
      'emptyCatchBlocks',
      'Errors caught and dropped',
      'Error handling',
      'A catch block has no body.',
    ),
    count(
      'catchesOfAnyError',
      'Catches any error',
      'Error handling',
      'A handler accepts every error type.',
    ),
    count(
      'blockingWaits',
      'Waits that block a thread',
      'Error handling',
      'A thread waits for work to finish.',
    ),
    count(
      'sharedStaticState',
      'Shared static state',
      'Error handling',
      'Calls share mutable static values.',
    ),
    count(
      'suppressedWarnings',
      'Suppressed warnings',
      'Warnings',
      'An instruction hides a warning.',
    ),
    count(
      'bangOperator',
      '"Not empty" claimed by hand',
      'Warnings',
      'A bang operator overrides a null check.',
    ),
    count('anyType', 'Untyped values', 'Warnings', 'A value uses the any type.'),
    count(
      'importantDeclarations',
      'Styles forced with !important',
      'Warnings',
      'A declaration overrides normal priority.',
    ),
    count('todoFixmeHack', 'Open notes in the code', 'Warnings', 'Comments mark work left to do.'),
  ]),
  ...section('Test volume', [
    range('testMethods', 'Tests', 'Tests', 'Methods marked as tests.'),
    range('testFiles', 'Test files', 'Tests', 'Files containing test code.', (f) =>
      f.isTestFile ? f.lines : 0,
    ),
    {
      id: 'testRatio',
      name: 'Test lines per product line',
      topic: 'Tests',
      hint: 'Test code relative to product code.',
      value: (s) => ratio(s.testLines, s.productLines),
    },
    {
      id: 'highCoverage',
      name: 'Files covered 90 % or more',
      topic: 'Coverage',
      hint: 'Tests run at least nine lines in ten.',
      rank: (f) =>
        (percent(f.coverage?.lines) ?? 0) >= 90 ? (percent(f.coverage?.lines) ?? 0) : 0,
    },
  ]),
];
