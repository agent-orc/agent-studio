import type { ChartOf } from '../models/round-widget';
import { CHARTS, EDGE_CASES } from '../testing/round-widgets.fixture';
import { columnsLayout } from './columns-layout';
import { deadlinesLayout } from './deadlines-layout';
import { axisLabels } from './label-layout';
import { lineLayout } from './line-layout';

const labelsOf = (chart: ChartOf<'line'>) => [...chart.points, ...(chart.expected ?? [])].map(point => point.label);
const edge = <Form extends 'columns' | 'line' | 'deadlines'>(data: keyof typeof EDGE_CASES, form: Form) =>
  EDGE_CASES[data].find(chart => chart.form === form) as ChartOf<Form>;

describe('axis labels', () => {
  const axis = (count: number, width: number, showAll = false) => axisLabels(
    Array.from({ length: count }, (_, index) => String(index + 1)), Array.from({ length: count }, (_, index) => (index + 0.5) * width / count), width, showAll);

  it('shows at most seven: the last one and every n-th before it', () => {
    expect(axis(7, 326).map(label => label.text)).toEqual(['1', '2', '3', '4', '5', '6', '7']);
    expect(axis(9, 326).map(label => label.text)).toEqual(['1', '3', '5', '7', '9']);
    expect(axis(30, 900).map(label => label.text)).toEqual(['5', '10', '15', '20', '25', '30']);
    expect(axis(9, 440, true)).toHaveLength(9);
  });

  it('leaves out more when the texts are too wide, and keeps the last', () => {
    const texts = ['Monday morning', 'Tuesday morning', 'Wednesday morning'];
    expect(axisLabels(texts, [50, 150, 250], 300).map(label => label.text)).toEqual(['Monday morning', 'Wednesday morning']);
    expect(axisLabels(texts, [20, 60, 100], 120).map(label => label.text)).toEqual(['Wednesday morning']);
    expect(axisLabels([], [], 120)).toEqual([]);
  });
});

describe('columns', () => {
  it('scales to the larger of value and goal and marks the named columns', () => {
    const { columns, goal } = columnsLayout(CHARTS.columns, 440, true);
    expect(columns[4].height).toBe(100);
    expect(goal).toBe(75);
    expect(columns.map(column => column.highlighted)).toEqual([...Array<boolean>(7).fill(false), true, true]);
  });

  it('draws one column, only zeros and the largest value', () => {
    const one = columnsLayout(edge('one', 'columns'), 440, true);
    expect(one.columns).toEqual([{ height: 100, highlighted: true }]);
    expect(one.values.map(value => value.text)).toEqual(['4']);
    const zero = columnsLayout(edge('zero', 'columns'), 440, true);
    expect(zero.columns.map(column => column.height)).toEqual([3, 3, 3]);
    expect(zero.goal).toBe(0);
    const largest = columnsLayout(edge('largest', 'columns'), 326, false);
    expect(largest.columns[0].height).toBe(100);
    expect(largest.values.map(value => value.text)).toEqual(['1,221,000', '1,250,000']);
  });

  it('puts the goal where it covers neither a value nor a column', () => {
    const chart = CHARTS.columns;
    const { goalLabel } = columnsLayout({ ...chart, goal: { label: 'Goal', value: 13 } }, 440, true);
    expect(goalLabel!.x).toBeGreaterThan(240);
    expect(goalLabel!.x).toBeLessThan(350);
  });
});

describe('line', () => {
  it('starts and ends at its points and continues with the forecast', () => {
    const chart = CHARTS.line;
    const layout = lineLayout(chart, labelsOf(chart), 440, 'large');
    expect(layout.dataPath).toMatch(/^M30\.0 /);
    expect(layout.dataPath).toContain(`L${layout.dataEnd!.x.toFixed(1)} ${layout.dataEnd!.y.toFixed(1)}`);
    expect(layout.expectedPath).toMatch(new RegExp(`^M${layout.dataEnd!.x.toFixed(1)} ${layout.dataEnd!.y.toFixed(1)}L`));
    expect(layout.expectedPath).toContain(`L${layout.expectedEnd!.x.toFixed(1)} ${layout.expectedEnd!.y.toFixed(1)}`);
    expect(layout.areaPath).toBeNull();
    expect(layout.beforePath).not.toBeNull();
    expect(layout.values.map(value => value.text)).toEqual(['82 %', '51 %']);
    expect(lineLayout(chart, labelsOf(chart), 260, 'small')).toMatchObject({ beforePath: null, axis: [], levels: [], values: [], height: 62 });
  });

  it('widens the range for a negative value and a thousandfold peak', () => {
    const chart: ChartOf<'line'> = {
      form: 'line', unit: '%', min: 0, max: 10,
      points: [{ label: 'Mon', value: 2 }, { label: 'Tue', value: -2 }, { label: 'Thu', value: 2000 }, { label: 'Fri', value: 2 }],
    };
    const layout = lineLayout(chart, labelsOf(chart), 326, 'large');
    expect(layout.hits).toHaveLength(4);
    expect(layout.levels.map(level => level.text)).toEqual(['-2', '999', '2,000']);
    expect(layout.dataEnd!.y).toBeCloseTo(147.73, 2);
    expect(layout.dataPath).toContain(' 148.0L');
    expect(layout.dataPath).toContain(' 14.0L');
    expect(layout.axis.map(label => label.text)).toEqual(['Mon', 'Tue', 'Thu', 'Fri']);
  });

  it('draws one point, only zeros and values beyond the range without leaving the chart', () => {
    const one = lineLayout(edge('one', 'line'), ['Mon'], 440, 'large');
    expect(one.dataPath).toBeNull();
    expect(one.dataEnd!.x).toBeGreaterThan(30);
    expect(one.hits).toHaveLength(1);
    const zero = lineLayout(edge('zero', 'line'), ['Mon', 'Tue', 'Wed'], 440, 'large');
    expect(zero.dataPath).toBe('M30.0 148.0L212.0 148.0L394.0 148.0');
    const chart = edge('largest', 'line');
    const largest = lineLayout(chart, labelsOf(chart), 326, 'large');
    for (const text of [one, zero, largest]) expect(JSON.stringify(text)).not.toMatch(/NaN|Infinity/);
    expect(largest.expectedEnd!.y).toBe(14);
    expect(largest.plotLeft).toBeGreaterThan(30);
    expect(largest.axis.length).toBeLessThanOrEqual(7);
  });
});

describe('deadlines', () => {
  const now = '2026-12-28T13:00:00Z';

  it('places the marks between start and end and "Now" at the time of the data', () => {
    const layout = deadlinesLayout(CHARTS.deadlines, now, 700, 'large');
    expect(layout.passed).toBe(350);
    expect(layout.marks.map(mark => Math.round(mark.left + mark.mark))).toEqual([250, 475, 513]);
    expect(layout.marks[0].label).toBe('Certificate');
    expect(layout.afterBelow).toBe(false);
  });

  it('leaves out texts without room but keeps every mark', () => {
    const { marks, afterBelow } = deadlinesLayout(edge('largest', 'deadlines'), now, 326, 'large');
    expect(marks).toHaveLength(12);
    expect(marks[0].time).not.toBeNull();
    expect(marks.some(mark => mark.time === null)).toBe(true);
    expect(afterBelow).toBe(true);
    expect(deadlinesLayout(CHARTS.deadlines, now, 260, 'small').marks).toHaveLength(1);
  });

  it('stays inside the chart when the range is empty or a time is broken', () => {
    const layout = deadlinesLayout(edge('zero', 'deadlines'), 'never', 326, 'large');
    expect(JSON.stringify(layout)).not.toMatch(/null,"left":null|NaN/);
    expect(layout.passed).toBe(0);
  });
});
