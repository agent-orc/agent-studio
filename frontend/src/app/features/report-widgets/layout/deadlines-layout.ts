import { deadlineTime } from '../models/chart-values';
import type { ChartOf, ChartSize } from '../models/round-widget';
import { clamp, firstFree, textWidth, type Box } from './label-layout';

interface DeadlineMark {
  readonly time: string | null;
  readonly label: string | null;
  /** The area with the texts and the mark. */
  readonly left: number;
  readonly width: number;
  /** The middle of the mark, from the left end of the area. */
  readonly mark: number;
}

interface DeadlinesLayout {
  readonly passed: number;
  readonly nowLeft: number;
  readonly marks: readonly DeadlineMark[];
  /** The text after the last deadline has no room beside "Now" and moves below. */
  readonly afterBelow: boolean;
}

const HIT_WIDTH = 24;
const TEXT_GAP = 6;
const NOW_WIDTH = textWidth('Now');

/** The small form shows the first deadline, the large one all of them. A text without room stays in the tooltip and the table. */
export function deadlinesLayout(chart: ChartOf<'deadlines'>, asOfUtc: string, width: number, size: ChartSize): DeadlinesLayout {
  const from = Date.parse(chart.fromUtc), span = Date.parse(chart.toUtc) - from;
  const x = (utc: string) => {
    const share = (Date.parse(utc) - from) / span;
    return Number.isFinite(share) ? clamp(share, 0, 1) * width : 0;
  };
  const taken: Box[] = [];
  const marks = chart.points.slice(0, size === 'large' ? undefined : 1).map((point): DeadlineMark => {
    const time = deadlineTime(chart, point.atUtc);
    const at = x(point.atUtc);
    const area = (time: string | null, label: string | null) => {
      const wide = Math.min(width, Math.max(HIT_WIDTH, textWidth(time ?? '', 12.5), textWidth(label ?? '')));
      const left = clamp(at - wide / 2, 0, width - wide);
      return { time, label, left, width: wide, mark: at - left, box: { left, right: left + wide + TEXT_GAP, top: 0, bottom: 1 } };
    };
    const shown = firstFree([area(time, point.label), area(time, null)], taken);
    if (shown) taken.push(shown.box);
    const { box: _, ...mark } = shown ?? area(null, null);
    return mark;
  });
  const now = x(asOfUtc);
  const nowLeft = clamp(now - NOW_WIDTH / 2, 0, Math.max(0, width - NOW_WIDTH));
  return { passed: now, nowLeft, marks, afterBelow: textWidth(chart.after ?? '') > width - nowLeft - NOW_WIDTH - TEXT_GAP };
}
