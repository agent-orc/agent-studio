import type { StudioIconName } from '@studio/ui/components/studio-icon/studio-icon.component';
import type { Finding, Latest, SourceFile } from '../quality-data';
import { percent, openCount } from '../metrics/catalog';

export type Question =
  | 'risk'
  | 'split'
  | 'good'
  | 'breaking'
  | 'reach'
  | 'apart'
  | 'ring'
  | 'added';
interface QuestionInfo {
  id: Question;
  label: string;
  icon: StudioIconName;
  advice: string;
}
const questions: QuestionInfo[] = [
  {
    id: 'risk',
    label: 'Where is a change risky?',
    icon: 'warn',
    advice:
      'Write the missing tests before the next change here. Start with the branches the change touches.',
  },
  {
    id: 'split',
    label: 'What should be split first?',
    icon: 'branch',
    advice:
      'Move one task at a time into its own file, with its tests. Take these first, because a split file that nobody touches gains nothing.',
  },
  {
    id: 'good',
    label: 'Which files are good examples?',
    icon: 'star',
    advice:
      'Name one of these in a card as the pattern to follow. They do one thing, stay short, and nearly every line is tested.',
  },
  {
    id: 'breaking',
    label: 'What keeps breaking?',
    icon: 'refresh',
    advice:
      'Look for the shared cause before the next repair. The third repair in one file is a sign that the design is wrong, not the line.',
  },
  {
    id: 'reach',
    label: 'Where does a fault reach far?',
    icon: 'send',
    advice: 'Test the public methods first. Every user of the file gains from them.',
  },
  {
    id: 'apart',
    label: 'What changes together but lives apart?',
    icon: 'link',
    advice:
      'Give both one owner: move the shared part into one feature, or put a contract between them.',
  },
  {
    id: 'ring',
    label: 'Which links close the ring?',
    icon: 'circle',
    advice: 'Cut the thin links first, with the number of links and of features they free.',
  },
  {
    id: 'added',
    label: 'What did the last deploy add?',
    icon: 'diff',
    advice: 'Fix these now. The author still knows the code, and the change is small.',
  },
];
export interface Answer {
  files: SourceFile[];
  reason: string;
  score: number;
  cut?: { from: string; to: string };
}
export function district(file: Pick<SourceFile, 'part' | 'feature'>) {
  return file.part + '/' + file.feature;
}
export function product(file: SourceFile) {
  return !file.isTestFile && !file.path.endsWith('.d.ts') && /\.(cs|ts)$/i.test(file.path);
}
export const nameOf = (f: SourceFile) => f.path.split('/').pop()!;
function covered(file: SourceFile) {
  return percent(file.coverage?.lines);
}
export function coverageText(file: SourceFile) {
  const rate = covered(file);
  return rate == null ? 'Not measured' : Number(rate.toFixed(2)) + '%';
}
export const openBranches = (f: SourceFile) => openCount(f.coverage?.branches);
const heat = (f: SourceFile) => f.branches * f.changes;
function openShare(f: SourceFile) {
  const lines = f.coverage?.lines;
  return lines?.total && Number.isFinite(lines.covered)
    ? (lines.total - lines.covered) / lines.total
    : null;
}
const wiring =
  /(?:^|[/.])(?:program\.cs|app\.ts|(?:main|bootstrap)\.ts|(?:[\w-]*?)(?:routes?|routing|registrations?|serviceregistration|servicecollectionextensions)\.(?:cs|ts))$/i;
function byScore(a: Answer, b: Answer) {
  return b.score - a.score;
}
export function answerQuestions(
  files: SourceFile[],
  data: Pick<Latest, 'rings' | 'changedTogetherPairs' | 'baseCommit' | 'baseLabel'>,
  items: Finding[],
) {
  const rows = files.filter(product);
  const paths = new Map(rows.map((f) => [f.path, f]));
  const answers: Record<Question, Answer[]> = {
    risk: [],
    split: [],
    good: [],
    breaking: [],
    reach: [],
    apart: [],
    ring: [],
    added: [],
  };
  const rules = new Map<string, Set<string>>();
  for (const item of items) {
    if (!item.isNew || item.isFixed || !data.baseCommit) continue;
    const set = rules.get(item.path) ?? new Set<string>();
    set.add(item.rule);
    rules.set(item.path, set);
  }
  const members = new Set<string>();
  const counts: string[] = [];
  for (const ring of data.rings ?? []) {
    if (ring.features.length < 2) continue;
    counts.push(ring.part + ' ' + ring.features.length);
    for (const feature of ring.features) members.add(ring.part + '/' + feature);
    for (const link of ring.linksToCut) {
      const from = ring.part + '/' + link.fromFeature,
        to = ring.part + '/' + link.toFeature;
      const sources = rows.filter(
        (f) =>
          district(f) === from &&
          f.uses.some((path) => {
            const target = paths.get(path);
            return target && district(target) === to;
          }),
      );
      answers.ring.push({
        cut: { from, to },
        files: sources,
        score: link.featuresFreed,
        reason: link.fileCount + ' files · frees ' + link.featuresFreed + ' features',
      });
    }
  }
  const ringFiles: SourceFile[] = [];
  for (const f of rows) {
    const files = [f],
      open = openShare(f),
      rate = covered(f);
    const complexity = f.branches + ' branches · ' + f.changes + ' changes';
    if (f.branches > 80 && f.changes >= 10 && open != null && open > 0.25)
      answers.risk.push({
        files,
        score: heat(f) * open,
        reason: complexity + ' · ' + coverageText(f) + ' covered',
      });
    if (f.branches > 200 && f.changes >= 15)
      answers.split.push({ files, score: heat(f), reason: complexity });
    if (
      f.changes >= 8 &&
      f.repairs === 0 &&
      f.usedByCount >= 10 &&
      f.branches >= 15 &&
      f.branches <= 80 &&
      f.lines <= 400 &&
      rate != null &&
      rate >= 90
    )
      answers.good.push({
        files,
        score: f.changes * f.usedByCount,
        reason:
          complexity +
          ' · ' +
          f.usedByCount +
          ' users · ' +
          f.lines +
          ' lines · ' +
          coverageText(f) +
          ' covered · 0 repairs',
      });
    if (f.repairs >= 2)
      answers.breaking.push({
        files,
        score: f.repairs,
        reason: f.repairs + ' repairs · ' + f.changes + ' changes',
      });
    if (f.usedByCount >= 15 && (f.coverage?.lines?.total ?? 0) >= 10 && open != null && open > 0.4)
      answers.reach.push({
        files,
        score: f.usedByCount * open,
        reason:
          f.usedByCount +
          ' users · ' +
          coverageText(f) +
          ' of ' +
          f.coverage?.lines?.total +
          ' lines covered',
      });
    if (members.has(district(f))) ringFiles.push(f);
    const added = rules.get(f.path);
    if (added)
      answers.added.push({
        files,
        reason: [...added].join(', ') + ' · ' + f.branches + ' branches',
        score: f.branches,
      });
  }
  for (const pair of data.changedTogetherPairs ?? []) {
    const a = paths.get(pair.fileA),
      b = paths.get(pair.fileB);
    if (!a || !b || district(a) === district(b) || wiring.test(a.path) || wiring.test(b.path))
      continue;
    answers.apart.push({
      files: [a, b],
      reason: pair.coChangeCount + ' changes together',
      score: pair.coChangeCount,
    });
  }
  for (const id of questions.map((q) => q.id)) {
    if (id === 'ring') continue;
    answers[id].sort(
      (a, b) => byScore(a, b) || (id === 'breaking' ? b.files[0].changes - a.files[0].changes : 0),
    );
  }
  const n = (q: Question) => answers[q].length;
  const base = data.baseCommit && (data.baseLabel || data.baseCommit.slice(0, 10));
  const findings: Record<Question, string> = {
    risk: n('risk') + ' files are complex, change often, and have open lines.',
    split: n('split') + ' files collect too much and change all the time.',
    good:
      n('good') + ' files change often, many others use them, and none needed a repair in 60 days.',
    breaking: n('breaking') + ' files needed two or more repairs in 60 days.',
    reach: 'Many files depend on these ' + n('reach') + ', and little of them is tested.',
    apart: n('apart') + ' pairs of files in different features keep changing in the same commit.',
    ring: members.size + ' features need each other in a ring. ' + counts.join(' · '),
    added: base
      ? 'Since ' + base + ', ' + n('added') + ' files broke a rule they kept before.'
      : 'No production deploy to compare yet.',
  };
  return questions.map((q) => {
    const rows = answers[q.id];
    const hits = new Map<string, string>();
    for (const answer of rows)
      for (const f of answer.files) if (!hits.has(f.path)) hits.set(f.path, answer.reason);
    if (q.id === 'ring')
      for (const f of ringFiles)
        if (!hits.has(f.path)) hits.set(f.path, 'In the ' + f.part + ' ring');
    return { ...q, rows, hits, finding: findings[q.id] };
  });
}
export type Report = ReturnType<typeof answerQuestions>[number];

export const measures = [
  { label: 'Complexity', value: (f: SourceFile) => f.branches },
  { label: 'Hot spots', value: heat },
  { label: 'Changes', value: (f: SourceFile) => f.changes },
  { label: 'Length', value: (f: SourceFile) => f.lines },
  { label: 'Users', value: (f: SourceFile) => f.usedByCount },
  { label: 'Lines without a test', value: (f: SourceFile) => openCount(f.coverage?.lines) },
  { label: 'New since', value: (f: SourceFile) => (f.status ? Number(f.status === 'New') : null) },
].map((measure) => ({ ...measure, key: measure.label }));
export function typical(good: Report, risk: Report) {
  const median = (r: Report, get: (f: SourceFile) => number | null) => {
    const values = r.rows
      .map((a) => get(a.files[0]))
      .filter((v) => v != null)
      .sort((a, b) => a - b);
    const i = Math.floor(values.length / 2);
    return values.length
      ? Number(((values[i] + values[values.length - 1 - i]) / 2).toFixed(2))
      : '–';
  };
  return (
    [
      ['Lines', (f) => f.lines],
      ['Longest method', (f) => f.longestMethodLines],
      ['Branches', (f) => f.branches],
      ['Files it uses', (f) => f.uses.length],
      ['Test files naming it', (f) => f.directTestCount],
      ['Lines covered', covered],
    ] as [string, (f: SourceFile) => number | null][]
  ).map(([label, get]) => ({ label, good: median(good, get), risk: median(risk, get) }));
}
