import type { SourceFile, Finding } from '../quality-data';
import { answerQuestions, typical } from './questions';
import { file } from './fixture';
import { draft } from './model';

const lines = (covered: number, total = 100) => ({ lines: { covered, total } });
const data = { baseCommit: 'base', baseLabel: 'Deploy 100' };
const has = (i: number, patch: Partial<SourceFile>) =>
  answerQuestions([file(patch)], data, [])[i].rows.length === 1;
describe('City questions', () => {
  it('requires all three risk thresholds and sorts by open share times branches and changes', () => {
    expect(has(0, {})).toBe(true);
    for (const patch of [
      { branches: 80 },
      { changes: 9 },
      { coverage: lines(75) },
      { coverage: undefined },
      { coverage: lines(0, 0) },
    ])
      expect(has(0, patch)).toBe(false);
    const rows = answerQuestions(
      [file({ branches: 100 }), file({ path: 'b.ts', coverage: lines(0) })],
      data,
      [],
    )[0].rows;
    expect(rows[0].score).toBe(810);
  });
  it('splits over 200 branches from change 15 even without coverage', () => {
    const edge = { branches: 201, changes: 15, coverage: undefined };
    expect(has(1, edge)).toBe(true);
    expect(has(1, { ...edge, branches: 200 })).toBe(false);
    expect(has(1, { ...edge, changes: 14 })).toBe(false);
  });
  it('requires every example limit, including both ends of the branch range', () => {
    const good = { branches: 15, changes: 8, usedByCount: 10, coverage: lines(90) };
    expect(has(2, good)).toBe(true);
    expect(has(2, { ...good, branches: 80 })).toBe(true);
    for (const patch of [
      { changes: 7 },
      { repairs: 1 },
      { usedByCount: 9 },
      { branches: 14 },
      { branches: 81 },
      { lines: 401 },
      { coverage: lines(89) },
      { coverage: undefined },
    ])
      expect(has(2, { ...good, ...patch })).toBe(false);
    const reports = answerQuestions([file(good), file({ path: 'Other.ts' })], data, []);
    expect(typical(reports[2], reports[0]).at(-1)).toMatchObject({ good: 90, risk: 74 });
  });
  it('orders two repairs before one and uses changes to break ties', () => {
    expect(has(3, { repairs: 1 })).toBe(false);
    const rows = answerQuestions(
      [file({ repairs: 2 }), file({ path: 'B.ts', changes: 11, repairs: 2, coverage: undefined })],
      data,
      [],
    )[3].rows;
    expect(rows.map((r) => r.files[0].path)).toEqual(['B.ts', 'src/A.cs']);
  });
  it('counts far reaching faults only with enough users and measured lines', () => {
    expect(has(4, { coverage: lines(5, 10) })).toBe(true);
    for (const patch of [
      { coverage: lines(6, 10) },
      { coverage: lines(0, 9) },
      { coverage: undefined },
      { coverage: lines(0), usedByCount: 14 },
    ])
      expect(has(4, patch)).toBe(false);
  });
  it('drops wiring, tests, missing files and pairs in the same feature', () => {
    const files = [
      file(),
      ...[
        'B.ts',
        'app.ts',
        'Program.cs',
        'app.routes.ts',
        'ServiceRegistration.cs',
        'test.ts',
        'same.cs',
      ].map((path) =>
        file({ path, feature: path === 'same.cs' ? 'A' : 'B', isTestFile: path === 'test.ts' }),
      ),
    ];
    const pairs = files.map((b) => ({
      part: 'core',
      fileA: files[0].path,
      fileB: b.path,
      coChangeCount: 10,
    }));
    const apart = answerQuestions(
      files,
      { ...data, changedTogetherPairs: [...pairs, { ...pairs[0], fileB: 'missing.cs' }] },
      [],
    )[5];
    expect(apart.rows).toHaveLength(1);
    expect(apart.hits.size).toBe(2);
    expect(draft(apart).prefill).toContain('B.ts');
  });
  it('follows the stored cut order and scopes members to their part', () => {
    const a = file({ uses: ['b.cs'] }),
      b = file({ feature: 'B', path: 'b.cs', uses: [a.path] });
    const cut = { fromFeature: 'A', toFeature: 'B', fileCount: 1, featuresFreed: 1 };
    const ring = {
      part: 'core',
      features: ['A', 'B'],
      linksToCut: [cut, { fromFeature: 'B', toFeature: 'A', fileCount: 1, featuresFreed: 3 }],
    };
    const report = answerQuestions(
      [a, b, file({ part: 'other', path: 'other.cs' })],
      { ...data, rings: [ring] },
      [],
    )[6];
    expect(report.rows.map((r) => r.files[0].path)).toEqual([a.path, b.path]);
    expect(report.hits.size).toBe(2);
    expect(answerQuestions([a], { ...data, rings: [] }, [])[6].hits.size).toBe(0);
  });
  it('counts each product file once since the base and skips fixed or old rules', () => {
    const a = file(),
      item: Finding = {
        path: a.path,
        rule: 'too-complex',
        part: 'core',
        isNew: true,
        isFixed: false,
      };
    const run = (items: Finding[], baseCommit: string | null = 'base') =>
      answerQuestions([a], { ...data, baseCommit }, items)[7].rows.length;
    expect(run([item, { ...item, rule: 'other' }])).toBe(1);
    expect(
      run([
        { ...item, isNew: false },
        { ...item, isFixed: true },
      ]),
    ).toBe(0);
    expect(run([item], null)).toBe(0);
  });
});
