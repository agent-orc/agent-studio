import { amountText, highlightedColumns, numberText } from '../models/chart-values';
import type { ChartOf } from '../models/round-widget';
import { axisLabels, clamp, firstFree, textWidth, type AxisLabel, type Box } from './label-layout';

interface PlacedText { readonly text: string; readonly x: number; readonly bottom: number }

interface ColumnsLayout {
  readonly columns: readonly { readonly height: number; readonly highlighted: boolean }[];
  /** Height of the goal line in percent of the plot. */
  readonly goal: number | null;
  readonly goalLabel: PlacedText | null;
  readonly values: readonly PlacedText[];
  readonly axis: readonly AxisLabel[];
}

const PLOT_HEIGHT = 150;
const COLUMN_GAP = 6;
const BAR_WIDTH = 24;
const LINE_HEIGHT = 15;
/** Up to this many columns name each of them on a wide screen. */
const ALL_NAMED = 9;
/** A column of zero keeps a visible foot. */
const FOOT = 3;

/** The large form also places the texts; the small form has none. */
export function columnsLayout(chart: ChartOf<'columns'>, width: number, wideScreen: boolean): ColumnsLayout {
  const values = chart.points.map(point => point.value);
  const top = Math.max(0, ...values, chart.goal?.value ?? 0);
  const share = (value: number) => top > 0 ? clamp(value / top * 100, 0, 100) : 0;
  const highlighted = highlightedColumns(chart);
  const columns = values.map((value, index) => ({ height: Math.max(FOOT, share(value)), highlighted: highlighted[index] }));
  const slot = (width + COLUMN_GAP) / Math.max(1, values.length);
  const centres = values.map((_, index) => index * slot + (slot - COLUMN_GAP) / 2);

  const taken: Box[] = [];
  const placed: PlacedText[] = [];
  const highest = values.indexOf(Math.max(...values));
  const named = [...values.keys()].filter(index => highlighted[index]).reverse();
  for (const index of new Set([...named, ...(highest < 0 ? [] : [highest])])) {
    const text = numberText(values[index]);
    const half = textWidth(text, 13) / 2;
    const x = clamp(centres[index], half, Math.max(half, width - half));
    const bottom = columns[index].height / 100 * PLOT_HEIGHT + FOOT;
    const free = firstFree([{ box: box(x - half, x + half, bottom) }], taken);
    if (!free) continue;
    taken.push(free.box);
    placed.push({ text, x, bottom });
  }

  const bars = columns.map(({ height }, index) => ({
    left: centres[index] - BAR_WIDTH / 2, right: centres[index] + BAR_WIDTH / 2, top: 0, bottom: height / 100 * PLOT_HEIGHT,
  }));
  const goal = chart.goal ? share(chart.goal.value) : null;
  return {
    columns, goal, values: placed,
    goalLabel: chart.goal && goal !== null
      ? goalLabel(`${chart.goal.label} ${amountText(chart.goal.value, chart.unit)}`, goal / 100 * PLOT_HEIGHT, width, centres, taken, bars) : null,
    axis: axisLabels(chart.points.map(point => point.label), centres, width, wideScreen && values.length <= ALL_NAMED),
  };
}

/** As far right as it covers no column; else beside the value labels; else over the plot. */
function goalLabel(
  text: string, line: number, width: number, centres: readonly number[], taken: readonly Box[], bars: readonly Box[],
): PlacedText {
  const half = textWidth(text) / 2 + 3;
  const places = [width, ...[...centres].reverse(), 0].map(x => clamp(x, half, Math.max(half, width - half)));
  const spots = [line + 3, line - LINE_HEIGHT - 3].filter(bottom => bottom >= 0)
    .flatMap(bottom => places.map(x => ({ text, x, bottom, box: box(x - half, x + half, bottom) })));
  const { x, bottom } = firstFree(spots, [...taken, ...bars]) ?? firstFree(spots, taken)
    ?? { x: width - half, bottom: PLOT_HEIGHT + LINE_HEIGHT + FOOT };
  return { text, x, bottom };
}

/** Measured from the bottom of the plot upwards. */
function box(left: number, right: number, bottom: number): Box {
  return { left, right, top: bottom, bottom: bottom + LINE_HEIGHT };
}
