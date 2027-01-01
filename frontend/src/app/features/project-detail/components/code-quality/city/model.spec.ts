import { address } from '../quality-data';
import { catalog } from '../metrics/catalog';
import { file } from './fixture';
import { answerQuestions } from './questions';
import { connections, dimension, ownRanking, picture } from './model';

describe('City buildings and links', () => {
  it('resolves ranked catalog IDs and previously saved option labels', () => {
    for (const metric of catalog.filter((m) => m.rank)) {
      expect(dimension(metric.id)).toEqual({ key: metric.id, label: metric.name, value: metric.rank });
    }
    expect(dimension('Files changed 10 times or more')).toEqual(dimension('changes'));
    expect(dimension('Hot spots').value(file({ branches: 10 }))).toBe(100);
    expect(dimension('unknown').label).toBe('Complexity');
  });
  it('retains the direction of the strongest five links and counts a source once per feature', () => {
    const a = file({ uses: ['b.cs', 'c.cs'] });
    const rows = [a, file({ feature: 'B', path: 'b.cs' }), file({ feature: 'B', path: 'c.cs' })];
    for (let i = 0; i < 7; i++)
      rows.push(file({ feature: 'D' + i, path: i + '.cs', uses: [a.path] }));
    rows.push(file({ feature: 'D6', path: 'more.cs', uses: [a.path] }));
    const links = connections(rows, a);
    expect(links).toHaveLength(5);
    expect(links[0]).toMatchObject({ from: 'core/D6', to: 'core/A', weight: 2, kind: 'used' });
    expect(links[1]).toMatchObject({ to: 'core/B', weight: 1, kind: 'uses' });
  });
  it('colours the good examples green and reduces only the background heights', () => {
    const good = file({ coverage: { lines: { total: 10, covered: 9 } }, branches: 50 });
    const rows = [good, file({ path: 'b.ts', branches: 50 })];
    const report = answerQuestions(rows, { baseCommit: null, baseLabel: null }, [])[2];
    const view = picture(rows, report, undefined, address(), false, [], report.rows);
    expect(view.tags).toEqual([good.path]);
    expect(view.buildings[0].tone).toBe('good-3');
    expect(view.buildings[0].height).toBeGreaterThanOrEqual(2.5);
    expect(view.buildings[1].height / view.buildings[0].height).toBeCloseTo(0.22);
  });
  it('ranks measured lines without a test, including real zeroes', () => {
    const rows = [
      file({ coverage: undefined }),
      file({ path: 'b.cs' }),
      file({ path: 'c.cs', coverage: { lines: { total: 10, covered: 10 } } }),
    ];
    expect(ownRanking(rows, 'Lines without a test').map((r) => r.score)).toEqual([26, 0]);
  });
});
