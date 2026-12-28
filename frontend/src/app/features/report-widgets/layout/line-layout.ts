import { amountText, numberText } from '../models/chart-values';
import type { ChartOf, ChartSize } from '../models/round-widget';
import { axisLabels, firstFree, textWidth, type AxisLabel, type Box } from './label-layout';

interface PlacedText { readonly text: string; readonly x: number; readonly y: number; readonly anchor: 'start' | 'middle' | 'end' }
interface Dot { readonly x: number; readonly y: number }

interface LineLayout {
  readonly width: number;
  readonly height: number;
  readonly plotLeft: number;
  readonly plotRight: number;
  readonly levels: readonly { readonly y: number; readonly text: string }[];
  readonly goalY: number | null;
  readonly goalLabel: PlacedText | null;
  readonly beforePath: string | null;
  readonly areaPath: string | null;
  readonly expectedPath: string | null;
  readonly dataPath: string | null;
  readonly expectedEnd: Dot | null;
  readonly dataEnd: Dot | null;
  readonly values: readonly PlacedText[];
  readonly axis: readonly AxisLabel[];
  /** One area to point at per entry, over the full height. */
  readonly hits: readonly { readonly x: number; readonly width: number }[];
}

const SMALL = { height: 62, left: 2, right: 8, top: 6, bottom: 5 };
const LARGE = { height: 170, left: 30, right: 46, top: 14, bottom: 22 };
const VALUE_SIZE = 13;

export function lineLayout(chart: ChartOf<'line'>, labels: readonly string[], width: number, size: ChartSize): LineLayout {
  const large = size === 'large';
  const frame = large ? LARGE : SMALL;
  const values = chart.points.map(point => point.value);
  const expected = (chart.expected ?? []).map(point => point.value);
  const before = large ? chart.before ?? [] : [];
  const all = [...values, ...expected];
  const count = Math.max(all.length, before.length);

  // Values beyond the given range widen it, so nothing is drawn outside the chart.
  const reach = [chart.min, chart.max, ...all, ...before, ...(chart.goal ? [chart.goal.value] : [])];
  const low = Math.min(...reach), high = Math.max(...reach);
  const levels = large ? [...new Set([low, (low + high) / 2, high])] : [];
  const shortText = (value: number) => chart.unit === '%' ? amountText(value, '%') : numberText(value);
  const endWidth = (list: readonly number[]) => list.length ? textWidth(shortText(list[list.length - 1]), VALUE_SIZE) + 11 : 0;
  const left = large ? Math.max(frame.left, ...levels.map(level => textWidth(numberText(level)) + 7)) : frame.left;
  const right = width - (large ? Math.max(frame.right, endWidth(expected.length ? expected : values)) : frame.right);

  const step = count > 1 ? (right - left) / (count - 1) : 0;
  const x = (index: number) => count > 1 ? left + index * step : (left + right) / 2;
  const y = (value: number) => high > low
    ? frame.top + (high - value) * (frame.height - frame.top - frame.bottom) / (high - low) : frame.height - frame.bottom;
  const path = (list: readonly number[], from = 0) => list.length < 2 ? null
    : list.map((value, index) => `${index ? 'L' : 'M'}${x(index + from).toFixed(1)} ${y(value).toFixed(1)}`).join('');

  const last = values.length - 1;
  const dataPath = path(values);
  const dataEnd = last < 0 ? null : { x: x(last), y: y(values[last]) };
  const expectedEnd = expected.length ? { x: x(all.length - 1), y: y(all[all.length - 1]) } : null;
  const goalY = chart.goal ? y(chart.goal.value) : null;

  const texts: PlacedText[] = [];
  const taken: Box[] = [];
  const place = (candidates: readonly PlacedText[], fontSize: number): PlacedText | null => {
    const free = firstFree(candidates.map(text => ({ text, box: textBox(text, fontSize) }))
      .filter(({ box }) => box.left >= left - 2 && box.right <= width && box.top >= 0 && box.bottom <= frame.height - frame.bottom + 4), taken);
    if (free) taken.push(free.box);
    return free?.text ?? null;
  };
  let goalLabel: PlacedText | null = null;
  if (large) {
    const end = expectedEnd ?? dataEnd;
    if (end) {
      const text: PlacedText = { text: shortText(all[all.length - 1]), x: end.x + 9, y: end.y + 4, anchor: 'start' };
      texts.push(text);
      taken.push(textBox(text, VALUE_SIZE));
    }
    if (chart.goal && goalY !== null) {
      const text = `${chart.goal.label} ${amountText(chart.goal.value, chart.unit)}`;
      goalLabel = place([goalY - 5, goalY + 13].flatMap((baseline): PlacedText[] => [
        { text, x: left + 4, y: baseline, anchor: 'start' }, { text, x: right - 4, y: baseline, anchor: 'end' },
      ]), 12);
    }
    if (expectedEnd && dataEnd) {
      const text = shortText(values[last]);
      const measured = place([-10, 19].flatMap((offset): PlacedText[] => [
        { text, x: dataEnd.x - 2, y: dataEnd.y + offset, anchor: 'end' },
        { text, x: dataEnd.x + 2, y: dataEnd.y + offset, anchor: 'start' },
      ]), VALUE_SIZE);
      if (measured) texts.push(measured);
    }
  }

  const floor = (frame.height - frame.bottom).toFixed(1);
  const hitWidth = count > 1 ? step : right - left;
  return {
    width, height: frame.height, plotLeft: left, plotRight: right,
    levels: levels.map(level => ({ y: y(level), text: numberText(level) })),
    goalY, goalLabel, beforePath: path(before), dataPath, dataEnd, expectedEnd,
    areaPath: dataPath && dataEnd && !expected.length ? `${dataPath}L${dataEnd.x.toFixed(1)} ${floor}L${x(0).toFixed(1)} ${floor}Z` : null,
    expectedPath: path([...values.slice(-1), ...expected], Math.max(0, last)),
    values: texts,
    axis: large ? axisLabels(labels.slice(0, count), labels.slice(0, count).map((_, index) => x(index)), width) : [],
    hits: Array.from({ length: count }, (_, index) => {
      const from = Math.max(0, x(index) - hitWidth / 2);
      return { x: from, width: Math.max(0, Math.min(width, x(index) + hitWidth / 2) - from) };
    }),
  };
}

function textBox({ text, x, y, anchor }: PlacedText, fontSize: number): Box {
  const wide = textWidth(text, fontSize);
  const left = anchor === 'start' ? x : anchor === 'end' ? x - wide : x - wide / 2;
  return { left, right: left + wide, top: y - fontSize + 2, bottom: y + 3 };
}
