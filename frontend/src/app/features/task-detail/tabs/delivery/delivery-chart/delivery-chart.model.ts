import { formatDate } from '@angular/common';
import type { CardDelivery, CardDeliveryLane } from '../../../../../models/card-delivery.model';
import { fileCount, shortTime } from '../delivery-view.model';

const MINUTE = 60_000;
const HOUR = 60 * MINUTE;
/** A longer time without an event is shortened to a fixed width. */
const PAUSE_MS = 8 * HOUR;
const PAUSE_WIDTH = 44;
/** The least room for each stretch of work between two pauses. The plot grows when the pauses leave less. */
const MIN_STRETCH = 24;
const EDGE = 14;
/** Upper bounds of one character of the 12 px label font, so a label that fits by count also fits on screen. */
const DIGIT = 7.8;
const LETTER = 7;
const MARK = 9;
const GAP = 4;
const MIN_BAR = 6;
const TICK_MINUTES = [15, 30, 60, 120, 180, 360, 720, 1440];

interface ChartBar { kind: 'attempt' | 'review'; x: number; width: number; label: string; hint: string }
interface ChartMark {
  kind: 'stop' | 'merge' | 'deploy';
  x: number;
  hint: string;
  /** Row the line to develop starts in, or null for a deploy. */
  from: number | null;
  label: string;
  labelX: number;
}
interface ChartRow { key: string; name: string; repair: boolean; bars: ChartBar[] }
interface ChartPause { x: number; width: number; label: string; hint: string }
interface ChartTick { x: number; labelX: number; label: string }
export interface ChartEvent { at: number; time: string; card: string; text: string }
export interface DeliveryChartLayout {
  width: number;
  rows: ChartRow[];
  marks: ChartMark[];
  pauses: ChartPause[];
  ticks: ChartTick[];
}

interface Span { from: number; to: number }
interface Interval extends Span { kind: 'attempt' | 'review'; number: number; running: boolean; open: boolean }

const at = (value: string): number => Date.parse(value);
export const textWidth = (text: string): number => Math.ceil([...text].reduce((sum, sign) => sum + (sign >= '0' && sign <= '9' ? DIGIT : LETTER), 0));
const clock = (time: number): string => formatDate(time, 'HH:mm', 'en-US');

function intervals(lane: CardDeliveryLane, now: number): Interval[] {
  const attempts = lane.attempts.map(item => {
    const running = !item.endedAt && item.status === 'running';
    return { kind: 'attempt' as const, number: item.number, from: at(item.startedAt), running, open: !item.endedAt && !running,
      to: item.endedAt ? at(item.endedAt) : running ? now : at(item.startedAt) };
  });
  const reviews = lane.reviews.flatMap(item => {
    const from = item.startedAt ?? item.endedAt;
    if (!from) return [];
    return [{ kind: 'review' as const, number: item.number, from: at(from), running: !item.endedAt, open: !item.startedAt,
      to: item.endedAt ? at(item.endedAt) : now }];
  });
  return [...attempts, ...reviews].map(item => ({ ...item, to: Math.max(item.from, item.to) })).sort((a, b) => a.from - b.from);
}

/** Deploys between the first event of the card and the deploy that took it live. */
function deploysInSpan(delivery: CardDelivery, first: number): { time: number; name: string; outcome: string; containsCard: boolean }[] {
  const items = (delivery.deploys?.items ?? []).map(item => ({ id: item.id, name: item.name, outcome: item.outcome,
    containsCard: item.containsCard, time: at(item.liveSince ?? item.startedAt) }));
  const live = items.find(item => item.id === delivery.deploys?.liveId);
  return items.filter(item => item.time >= first && (!live || item.time <= live.time)).sort((a, b) => a.time - b.time);
}

/**
 * The time scale: proportional, with every pause over eight hours cut to a fixed width.
 * Its width is the given one, or more when many pauses would use up the room of the work.
 */
function timeScale(spans: Span[], width: number, right: number) {
  const ordered = [...spans].sort((a, b) => a.from - b.from);
  const active: Span[] = [];
  for (const span of ordered) {
    const last = active.at(-1);
    if (last && span.from - last.to <= PAUSE_MS) last.to = Math.max(last.to, span.to);
    else active.push({ ...span });
  }
  const total = active.reduce((sum, span) => sum + span.to - span.from, 0);
  const fixed = EDGE + right + PAUSE_WIDTH * (active.length - 1);
  const room = Math.max(width - fixed, MIN_STRETCH * active.length);
  const perMs = room / Math.max(total, MINUTE);
  let x = EDGE;
  const parts = active.map(span => {
    const part = { ...span, x };
    x += (span.to - span.from) * perMs + PAUSE_WIDTH;
    return part;
  });
  const position = (time: number): number => {
    const part = parts.filter(item => item.from <= time).at(-1) ?? parts[0];
    return part.x + (Math.min(time, part.to) - part.from) * perMs;
  };
  return { parts, perMs, position, width: fixed + room };
}

/** Takes the free places for labels on one line, so two labels never touch. */
class LabelLine {
  private readonly taken: Span[] = [];
  constructor(private readonly width: number) {}
  block(from: number, to: number): void { this.taken.push({ from, to }); }
  take(from: number, width: number): boolean {
    const to = from + width;
    if (from < 0 || to > this.width || this.taken.some(item => from < item.to + GAP && to > item.from - GAP)) return false;
    this.taken.push({ from, to });
    return true;
  }
}

function layoutBars(items: Interval[], position: (time: number) => number, width: number): ChartBar[] {
  let free = 0;
  return items.map(item => {
    const word = item.kind === 'attempt' ? 'Attempt' : 'Review';
    const x = Math.min(Math.max(position(item.from), free), width - MIN_BAR);
    const size = Math.max(MIN_BAR, position(item.to) - x);
    free = x + size + 2;
    const label = [`${word} ${item.number}`, `${item.number}`].find(text => textWidth(text) + 2 * GAP <= size) ?? '';
    const time = item.running ? `runs since ${shortTime(item.from)}`
      : item.open ? `${shortTime(item.to)}, ${item.kind === 'attempt' ? 'end' : 'start'} not recorded`
        : `${shortTime(item.from)} to ${shortTime(item.to)}`;
    return { kind: item.kind, x, width: size, label, hint: `${word} ${item.number}: ${time}` };
  });
}

function layoutTicks(scale: ReturnType<typeof timeScale>, pauses: ChartPause[], width: number): ChartTick[] {
  const step = TICK_MINUTES.find(minutes => minutes * MINUTE * scale.perMs >= 72) ?? 1440;
  const line = new LabelLine(width);
  for (const pause of pauses) line.block(pause.x, pause.x + pause.width);
  const ticks: ChartTick[] = [];
  let day = '';
  for (const part of scale.parts) {
    const start = new Date(part.from);
    start.setMinutes(Math.ceil(start.getMinutes() / 15) * 15, 0, 0);
    for (let time = start.getTime(); time <= part.to; time += 15 * MINUTE) {
      const date = new Date(time);
      if ((date.getHours() * 60 + date.getMinutes()) % step !== 0) continue;
      const today = formatDate(time, 'd MMM', 'en-US');
      const label = today === day ? clock(time) : `${today}, ${clock(time)}`;
      const x = scale.position(time);
      const size = textWidth(label);
      const labelX = Math.min(Math.max(0, x - size / 2), width - size);
      if (!line.take(labelX, size)) continue;
      day = today;
      ticks.push({ x, labelX, label });
    }
  }
  return ticks;
}

/** Places every event of the delivery. Null when the card has no event yet. The plot is at least `available` wide. */
export function layoutDeliveryChart(delivery: CardDelivery, now: number, available: number): DeliveryChartLayout | null {
  const lanes = delivery.lanes.map(lane => ({ lane, items: intervals(lane, now) }));
  const mergedAt = delivery.merge?.at ? at(delivery.merge.at) : null;
  const points = [...lanes.flatMap(({ lane }) => lane.stops.map(stop => at(stop.at))), ...(mergedAt === null ? [] : [mergedAt])];
  const own: Span[] = [...lanes.flatMap(({ items }) => items), ...points.map(time => ({ from: time, to: time }))];
  if (own.length === 0) return null;
  const deploys = deploysInSpan(delivery, Math.min(...own.map(item => item.from)));
  // The merge is mostly the last event. Its label gets its own room at the right edge.
  const mergeLabel = mergedAt === null ? '' : `Merged ${clock(mergedAt)}`;
  const right = mergedAt === null ? EDGE : MARK + GAP + textWidth(mergeLabel);
  const scale = timeScale([...own, ...deploys.map(item => ({ from: item.time, to: item.time }))], available, right);
  const { position, width } = scale;

  const pauses = scale.parts.slice(1).map((part, index): ChartPause => {
    const before = scale.parts[index];
    const hours = Math.round((part.from - before.to) / HOUR);
    const length = hours < 48 ? `${hours} h` : `${Math.round(hours / 24)} d`;
    return { x: part.x - PAUSE_WIDTH, width: PAUSE_WIDTH, label: length, hint: `${length} without an event, shortened` };
  });

  const marks: ChartMark[] = [
    ...lanes.flatMap(({ lane }, from) => lane.stops.map((stop): ChartMark => ({ kind: 'stop', from, x: position(at(stop.at)), labelX: 0,
      label: stop.files ? fileCount(stop.files.length) : '',
      hint: `Merge stopped ${shortTime(stop.at)}${stop.files ? `, ${fileCount(stop.files.length)} clashed` : ''}` }))),
    ...(mergedAt === null ? [] : [{ kind: 'merge' as const, x: position(mergedAt), labelX: 0, label: mergeLabel,
      from: Math.max(0, delivery.lanes.findIndex(lane => lane.key === delivery.merge?.throughKey)),
      hint: `Merged ${shortTime(mergedAt)}${delivery.merge?.throughKey ? ` through ${delivery.merge.throughKey}` : ''}` }]),
  ];
  const events = new LabelLine(width);
  for (const mark of marks) events.block(mark.x - MARK, mark.x + MARK);
  for (const mark of [...marks].sort((a, b) => Number(b.kind === 'merge') - Number(a.kind === 'merge') || a.x - b.x)) {
    // The number alone still tells how many files clashed.
    const texts = mark.kind === 'stop' ? [mark.label, mark.label.split(' ')[0]] : [mark.label];
    const placed = texts.filter(Boolean).flatMap(label => {
      const size = textWidth(label);
      return [mark.x + MARK + GAP, mark.x - MARK - GAP - size].map(labelX => ({ label, labelX, size }));
    }).find(option => events.take(option.labelX, option.size));
    mark.label = placed?.label ?? '';
    mark.labelX = placed?.labelX ?? 0;
  }
  const numbers = new LabelLine(width);
  const shipped = deploys.map((item): ChartMark => {
    const x = position(item.time);
    const size = textWidth(item.name);
    const labelX = Math.min(Math.max(0, x - size / 2), width - size);
    return { kind: 'deploy', x, from: null, labelX, label: numbers.take(labelX, size) ? item.name : '',
      hint: `Deploy ${item.name} ${item.outcome === 'rolled-back' ? 'rolled back' : 'live'} ${shortTime(item.time)}${item.containsCard ? ', contains this card' : ''}` };
  });
  return {
    width, pauses, marks: [...marks, ...shipped], ticks: layoutTicks(scale, pauses, width),
    rows: lanes.map(({ lane, items }) => ({ key: lane.key, name: lane.repair ? lane.key : 'This card', repair: lane.repair,
      bars: layoutBars(items, position, width) })),
  };
}

/** The same events as sentences for the table that screen readers get. */
export function deliveryEvents(delivery: CardDelivery, now: number): ChartEvent[] {
  const rows: ChartEvent[] = delivery.lanes.flatMap(lane => {
    const card = lane.repair ? lane.key : 'This card';
    return [
      ...intervals(lane, now).map(item => ({ at: item.from, card, time: item.running ? `since ${shortTime(item.from)}`
        : item.open ? shortTime(item.to) : `${shortTime(item.from)} to ${shortTime(item.to)}`,
      text: `${item.kind === 'attempt' ? 'Attempt' : 'Review'} ${item.number}` })),
      ...lane.stops.map(stop => ({ at: at(stop.at), card, time: shortTime(stop.at),
        text: `Merge stopped${stop.files ? `, ${fileCount(stop.files.length)}` : ''}` })),
    ];
  });
  const { merge } = delivery;
  if (merge?.at) rows.push({ at: at(merge.at), card: merge.throughKey ?? 'This card', time: shortTime(merge.at), text: 'Merged' });
  if (rows.length === 0) return rows;
  const first = Math.min(...rows.map(row => row.at));
  for (const item of deploysInSpan(delivery, first))
    rows.push({ at: item.time, card: delivery.integrationBranch, time: shortTime(item.time),
      text: `Deploy ${item.name}${item.outcome === 'rolled-back' ? ', rolled back' : ''}` });
  return rows.sort((a, b) => a.at - b.at);
}
