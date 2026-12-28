import { CHARTS, EDGE_CASES, notMeasured, widgetOf } from '../testing/round-widgets.fixture';
import { captionOf, chartValues, hasValues, spokenHeadline, tooltipText } from './chart-values';

const words = (chart: Parameters<typeof chartValues>[0]) => chartValues(chart).map(row => [row.label, ...row.facts].join(' | '));

describe('chart values', () => {
  it('puts every form into words', () => {
    expect(words(CHARTS.columns).slice(6)).toEqual(['22 | 2 cards | Before', '23 | 13 cards | This week', '24 | 12 cards | This week', 'Goal | 12 cards']);
    expect(words(CHARTS.line).slice(3, 5)).toEqual(['Thu | 51 % | Last week 63 %', 'Fri | 66 % expected | Last week 78 %']);
    expect(words(CHARTS.line).at(-1)).toBe('Limit | 90 %');
    expect(words(CHARTS.bars)[0]).toBe('Coding | 14.5 h');
    expect(words(CHARTS.meter)[0]).toBe('Disk | 71 % now | Last night 58 % | Limit 90 %');
    expect(words(CHARTS.grid)).toEqual(['Green | 245', 'Unstable | 5']);
    expect(words(CHARTS.runs)[0]).toBe('Lane order on the board | 3 of 14 runs red');
    expect(words(CHARTS.parts)[1]).toBe('In progress | 5 of 25');
    expect(words(CHARTS.deadlines)[0]).toMatch(/^\d\d:\d\d \| Certificate \| expires today$/);
    expect(words(CHARTS.deadlines).at(-1)).toBe('After | Tomorrow: 2 more');
    expect(words(CHARTS.list)[2]).toBe('Sign-in | 3 failures | Worse');
  });

  it('keeps values of last week that reach beyond the points', () => {
    expect(words({ form: 'line', unit: '%', min: 0, max: 9, points: [{ label: 'Mon', value: 1 }], before: [2, 3] }))
      .toEqual(['Mon | 1 % | Last week 2 %', 'No. 2 | Last week 3 %']);
  });

  it('writes large figures with separators and one fact per tooltip line', () => {
    expect(tooltipText(chartValues(EDGE_CASES.largest[2])[0])).toBe('A very long name of a step in the pipeline\n1,250,000 tokens');
  });

  it('adds the weekday when the deadlines cover several days', () => {
    const chart = { ...CHARTS.deadlines, toUtc: '2026-12-31T20:00:00Z' };
    expect(chartValues(chart)[0].label).toMatch(/^Mon \d\d:\d\d$/);
    expect(chartValues({ ...chart, points: [{ atUtc: 'soon', label: 'Broken', words: '' }] })[0]).toEqual({ label: 'No time', facts: ['Broken'] });
  });

  it('names the number under runs and grid when the server sends no caption', () => {
    expect(captionOf(widgetOf(CHARTS.grid))).toBe('250 tests, 5 unstable');
    expect(captionOf(widgetOf(CHARTS.grid, { caption: undefined }))).toBe('250 in total, 5 unstable');
    expect(captionOf(widgetOf(CHARTS.runs))).toBe('6 of 42 runs red');
    expect(captionOf(widgetOf(CHARTS.bars))).toBeNull();
  });

  it('sees an empty chart in every form', () => {
    for (const chart of Object.values(CHARTS)) expect(hasValues(chart), chart.form).toBe(true);
    expect(hasValues({ form: 'columns', unit: '', points: [] })).toBe(false);
    expect(hasValues({ form: 'line', unit: '', min: 0, max: 1, points: [] })).toBe(false);
    expect(hasValues({ form: 'bars', unit: '', rows: [] })).toBe(false);
    expect(hasValues({ ...CHARTS.grid, all: 0, open: 0 })).toBe(false);
    expect(hasValues({ form: 'runs', rows: [{ label: 'New test', runs: [] }] })).toBe(false);
    expect(hasValues({ form: 'parts', parts: [] })).toBe(false);
    expect(hasValues({ ...CHARTS.deadlines, points: [], after: undefined })).toBe(false);
  });

  it('speaks name and headline', () => {
    const { name, headline } = notMeasured(CHARTS.grid);
    expect(spokenHeadline(name, headline)).toBe('Unstable tests: 5 tests are unstable, 2 fewer than yesterday');
  });
});
