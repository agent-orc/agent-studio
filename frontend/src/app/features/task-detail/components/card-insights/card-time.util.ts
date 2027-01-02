import type { CardPhase, CardPhaseSpan, CardPhaseTimes } from '../../../../domain/tasks/card-phase-times.model';
import { formatDayTime } from '../../../../services/format.util';
import { formatDuration } from '../prompt-pane/overview-pane/overview-pane-formatters';

/** A wait longer than this is drawn shorter, so the work beside it stays readable. */
const LONG_PAUSE_SECONDS = 8 * 3600;
/** Share of the drawn time that a shortened pause takes. */
const SHORT_PAUSE_SHARE = 0.08;
/** A day label begins at its midnight; on a phone these distances, in percent of the axis, keep the labels apart. */
const AFTER_START = 28;
const BEFORE_END = 42;
const BETWEEN_DAYS = 18;

export const PHASES: readonly { phase: CardPhase; label: string; work: boolean }[] = [
  { phase: 'building', label: 'Building', work: true },
  { phase: 'review', label: 'Review', work: true },
  { phase: 'waiting', label: 'Waiting', work: false },
  { phase: 'waits-for-you', label: 'Waits for you', work: false },
];

interface TimeBar {
  from: string;
  left: number;
  width: number;
  shortened: boolean;
  text: string;
}

interface TimeRow {
  phase: CardPhase;
  label: string;
  work: boolean;
  total: string;
  bars: TimeBar[];
}

export interface TimeView {
  note: string;
  start: string;
  end: string;
  rows: TimeRow[];
  days: { label: string; left: number }[];
  shortened: number;
}

/** `3d 2h` from one day on, else the shared duration format. */
export function spanText(seconds: number): string {
  if (seconds < 86_400) return formatDuration(seconds);
  const hours = Math.floor(seconds / 3600);
  return hours % 24 > 0 ? `${Math.floor(hours / 24)}d ${hours % 24}h` : `${hours / 24}d`;
}

export function timeView(times: CardPhaseTimes): TimeView {
  const isLong = (span: CardPhaseSpan) => !workPhase(span.phase) && length(span) > LONG_PAUSE_SECONDS;
  const drawn = times.spans.filter(span => !isLong(span)).reduce((sum, span) => sum + length(span), 0);
  const weight = (span: CardPhaseSpan) => isLong(span) ? Math.max(drawn * SHORT_PAUSE_SHARE, 1) : length(span);
  const total = times.spans.reduce((sum, span) => sum + weight(span), 0) || 1;
  const bars: (TimeBar & { phase: CardPhase })[] = [];
  const days: TimeView['days'] = [];
  let left = 0;
  for (const span of times.spans) {
    const width = weight(span) / total * 100;
    const shortened = isLong(span);
    bars.push({
      phase: span.phase, from: span.from, left, width, shortened,
      text: `${phaseLabel(span.phase)}, ${formatDayTime(span.from)} to ${formatDayTime(span.to)}, ${spanText(length(span))}${shortened ? ', drawn shorter' : ''}`,
    });
    for (const midnight of midnights(span)) {
      const at = left + width * (midnight - Date.parse(span.from)) / 1000 / length(span);
      if (at >= AFTER_START && at <= 100 - BEFORE_END && at - (days.at(-1)?.left ?? 0) >= BETWEEN_DAYS) {
        days.push({ label: formatDayTime(new Date(midnight).toISOString()).split(',')[0], left: at });
      }
    }
    left += width;
  }
  return {
    note: `${spanText(times.seconds)}${times.open ? ' so far' : ''}`,
    start: formatDayTime(times.from),
    end: times.open ? 'now' : formatDayTime(times.to),
    rows: PHASES.map(row => ({
      ...row,
      total: spanText(times.totals.find(item => item.phase === row.phase)?.seconds ?? 0),
      bars: bars.filter(bar => bar.phase === row.phase),
    })),
    days,
    shortened: bars.filter(bar => bar.shortened).length,
  };
}

const workPhase = (phase: CardPhase) => phase === 'building' || phase === 'review';
const phaseLabel = (phase: CardPhase) => PHASES.find(row => row.phase === phase)?.label ?? phase;
const length = (span: CardPhaseSpan) => (Date.parse(span.to) - Date.parse(span.from)) / 1000;

/** Local midnights inside the span. */
function midnights(span: CardPhaseSpan): number[] {
  const found: number[] = [];
  const day = new Date(span.from);
  for (day.setHours(24, 0, 0, 0); day.getTime() < Date.parse(span.to); day.setHours(24, 0, 0, 0)) found.push(day.getTime());
  return found;
}
