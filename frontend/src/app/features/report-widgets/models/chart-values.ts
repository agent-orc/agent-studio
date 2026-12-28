import type { Chart, ChartOf, Headline, Judgement, RoundWidget } from './round-widget';

/** One value of a chart in words. The tooltip and the table read the same rows, so they cannot disagree. */
export interface ChartValue { readonly label: string; readonly facts: readonly string[] }

const NUMBER = new Intl.NumberFormat('en-US', { maximumFractionDigits: 2 });
const DAY_MS = 86_400_000;
const JUDGEMENT_WORDS: Readonly<Record<Judgement, string>> = { good: 'Good', watch: 'Watch', worse: 'Worse', same: 'No change' };

export function numberText(value: number): string {
  return NUMBER.format(value);
}

export function amountText(value: number, unit: string): string {
  return `${numberText(value)} ${unit}`.trim();
}

/** Values of one chart in the order in which they are drawn; figures without a mark of their own come last. */
export function chartValues(chart: Chart): readonly ChartValue[] {
  switch (chart.form) {
    case 'columns': return [
      ...chart.points.map((point, index) => ({
        label: point.label,
        facts: [amountText(point.value, chart.unit), ...(chart.groups ? [chart.groups[highlightedColumns(chart)[index] ? 0 : 1]] : [])],
      })),
      ...goalValue(chart),
    ];
    case 'line': return [...lineValues(chart), ...goalValue(chart)];
    case 'bars': return chart.rows.map(row => ({ label: row.label, facts: [amountText(row.value, chart.unit)] }));
    case 'meter': return chart.rows.map(row => ({
      label: row.label,
      facts: [`${amountText(row.value, '%')} now`, `${chart.markLabel} ${amountText(row.mark, '%')}`, `Limit ${amountText(chart.limit, '%')}`],
    }));
    case 'grid': {
      const open = openCount(chart);
      return [
        { label: chart.goodLabel, facts: [numberText(chart.all - open)] },
        { label: chart.openLabel, facts: [numberText(open)] },
      ];
    }
    case 'runs': return chart.rows.map(row => ({ label: row.label, facts: [redRunsText(redRuns(row.runs), row.runs.length)] }));
    case 'parts': {
      const all = numberText(chart.parts.reduce((sum, part) => sum + part.value, 0));
      return chart.parts.map(part => ({ label: part.label, facts: [`${numberText(part.value)} of ${all}`] }));
    }
    case 'deadlines': return [
      ...chart.points.map(point => ({ label: deadlineTime(chart, point.atUtc), facts: [point.label, point.words].filter(Boolean) })),
      ...(chart.after ? [{ label: 'After', facts: [chart.after] }] : []),
    ];
    case 'list': return chart.rows.map(row => ({ label: row.label, facts: [row.words, JUDGEMENT_WORDS[row.tone]].filter(Boolean) }));
  }
}

export function tooltipText(value: ChartValue): string {
  return [value.label, ...value.facts].join('\n');
}

/** False when a chart would be an empty frame. */
export function hasValues(chart: Chart): boolean {
  switch (chart.form) {
    case 'columns': return chart.points.length > 0;
    case 'line': return chart.points.length + (chart.expected?.length ?? 0) > 0;
    case 'grid': return chart.all > 0;
    case 'parts': return chart.parts.length > 0;
    case 'deadlines': return chart.points.length > 0 || !!chart.after;
    case 'runs': return chart.rows.some(row => row.runs.length > 0);
    default: return chart.rows.length > 0;
  }
}

/** Which columns stand out; the last one when the data names none. */
export function highlightedColumns(chart: ChartOf<'columns'>): readonly boolean[] {
  const named = chart.points.some(point => point.highlighted !== undefined);
  return chart.points.map((point, index) => named ? point.highlighted === true : index === chart.points.length - 1);
}

export function openCount(chart: ChartOf<'grid'>): number {
  return Math.min(Math.max(chart.open, 0), chart.all);
}

export function redRuns(runs: readonly boolean[]): number {
  return runs.filter(green => !green).length;
}

/** The time on this device; with the weekday when the range covers more than one day. */
export function deadlineTime(chart: ChartOf<'deadlines'>, atUtc: string): string {
  const at = new Date(atUtc);
  if (Number.isNaN(at.getTime())) return 'No time';
  const from = new Date(chart.fromUtc), to = new Date(chart.toUtc);
  const manyDays = to.getTime() - from.getTime() > DAY_MS || from.toDateString() !== at.toDateString();
  const clock = at.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' });
  return manyDays ? `${at.toLocaleDateString('en-GB', { weekday: 'short' })} ${clock}` : clock;
}

/** The line under a small chart. Runs and grid always name their number there, because colour alone does not. */
export function captionOf(widget: RoundWidget): string | null {
  if (widget.caption) return widget.caption;
  const chart = widget.chart;
  if (chart?.form === 'grid') return `${numberText(chart.all)} in total, ${numberText(openCount(chart))} ${chart.openLabel.toLowerCase()}`;
  if (chart?.form === 'runs') {
    const runs = chart.rows.flatMap(row => row.runs);
    return redRunsText(redRuns(runs), runs.length);
  }
  return null;
}

/** What a screen reader says for the chart as a whole. */
export function spokenHeadline(name: string, headline: Headline): string {
  return `${name}: ${[`${headline.value} ${headline.words}`.trim(), headline.compare].filter(Boolean).join(', ')}`;
}

function lineValues(chart: ChartOf<'line'>): ChartValue[] {
  const all = [...chart.points, ...(chart.expected ?? [])];
  const before = chart.before ?? [];
  return Array.from({ length: Math.max(all.length, before.length) }, (_, index) => {
    const point = all.at(index);
    return {
      label: point?.label ?? `No. ${index + 1}`,
      facts: [
        ...(point ? [`${amountText(point.value, chart.unit)}${index >= chart.points.length ? ' expected' : ''}`] : []),
        ...(index < before.length ? [`Last week ${amountText(before[index], chart.unit)}`] : []),
      ],
    };
  });
}

function goalValue(chart: ChartOf<'columns'> | ChartOf<'line'>): ChartValue[] {
  return chart.goal ? [{ label: chart.goal.label, facts: [amountText(chart.goal.value, chart.unit)] }] : [];
}

function redRunsText(red: number, all: number): string {
  return `${numberText(red)} of ${numberText(all)} runs red`;
}
