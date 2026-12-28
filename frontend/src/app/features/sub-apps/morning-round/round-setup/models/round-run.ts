import { clock, counted } from '../../models/round-text';

export interface RoundRunMember {
  readonly instanceId: string;
  readonly roleId: string;
  readonly state: 'waiting' | 'running' | 'written' | 'failed';
  readonly startedAtUtc: string | null;
  readonly finishedAtUtc: string | null;
  readonly tokens: number;
  readonly reason?: string;
  readonly skills: readonly string[];
}

/** One entry of `GET /api/projects/{p}/morning-round/runs`, newest first. */
export interface RoundRun {
  readonly id: string;
  readonly startedAtUtc: string;
  readonly finishedAtUtc: string | null;
  readonly startedBy: { readonly kind: 'schedule' | 'person'; readonly name: string };
  readonly tokens: number;
  readonly members: readonly RoundRunMember[];
}

/** What a member did in the run of today, and since then. */
export interface RunEntry {
  readonly member: RoundRunMember;
  /** The newest entry of the same member in a run after it. */
  readonly again: RoundRunMember | null;
}

export interface RunOfToday {
  readonly run: RoundRun;
  readonly entries: readonly RunEntry[];
}

export interface RunScale {
  readonly startMs: number;
  readonly minutes: number;
  readonly ticks: readonly { readonly minute: number; readonly label: string }[];
}

const MINUTE_MS = 60_000;
/** Steps between the times above the bars. */
const STEPS = [5, 10, 15, 30, 60, 120, 240, 480];
const time = (utc: string | null) => utc === null ? NaN : Date.parse(utc);
const isWriting = (member: RoundRunMember) => member.state === 'waiting' || member.state === 'running';

export function isOpen(run: RoundRun): boolean {
  return run.finishedAtUtc === null;
}

/**
 * The run that shows the day: the one with the most members, the newest of
 * several. A run after it, such as "Write again" of one member, stands with its
 * members and does not hide the others.
 */
export function runOfToday(runs: readonly RoundRun[], now: Date): RunOfToday | null {
  const today = runs.filter(run => new Date(run.startedAtUtc).toDateString() === now.toDateString())
    .sort((a, b) => time(b.startedAtUtc) - time(a.startedAtUtc));
  const most = Math.max(...today.map(run => run.members.length));
  const run = today.find(candidate => candidate.members.length === most);
  if (!run) return null;
  const later = today.slice(0, today.indexOf(run)).flatMap(candidate => candidate.members);
  const start = (member: RoundRunMember) => time(member.startedAtUtc) || Infinity;
  return {
    run,
    entries: [...run.members, ...later.filter((member, index) => !run.members.some(row => row.instanceId === member.instanceId)
      && later.findIndex(row => row.instanceId === member.instanceId) === index)]
      .sort((a, b) => start(a) === start(b) ? 0 : start(a) - start(b))
      .map(member => ({ member, again: later.find(row => row !== member && row.instanceId === member.instanceId) ?? null })),
  };
}

/** The member writes now, in this run or again. */
export function writes(entry: RunEntry): boolean {
  return isWriting(entry.again ?? entry.member);
}

/** The time axis of a run, from its start to the last member who wrote. */
export function scaleOf(run: RoundRun, nowMs: number): RunScale {
  const startMs = time(run.startedAtUtc);
  const ends = run.members.map(member => member.state === 'running' ? nowMs : time(member.finishedAtUtc)).filter(Number.isFinite);
  const minutes = Math.max(10, ...ends.map(end => (end - startMs) / MINUTE_MS));
  const step = STEPS.find(candidate => minutes / candidate < 4) ?? Math.ceil(minutes / 4);
  return {
    startMs, minutes,
    ticks: Array.from({ length: Math.floor(minutes / step) + 1 }, (_, index) => ({ minute: index * step, label: clock(new Date(startMs + index * step * MINUTE_MS)) })),
  };
}

/** Where the bar of a member stands on the axis, in percent; null before the member started or outside this run. */
export function barOf(member: RoundRunMember, scale: RunScale, nowMs: number): { readonly start: number; readonly width: number } | null {
  const from = (time(member.startedAtUtc) - scale.startMs) / MINUTE_MS;
  const to = ((member.state === 'running' ? nowMs : time(member.finishedAtUtc)) - scale.startMs) / MINUTE_MS;
  if (!Number.isFinite(from) || !Number.isFinite(to) || from > scale.minutes) return null;
  const start = Math.max(0, from) / scale.minutes * 100;
  return { start, width: Math.max(1, Math.min(100, Math.max(0, to) / scale.minutes * 100) - start) };
}

/** "24 min" or "1 h 5 min"; null while one of the two moments is missing. */
export function durationText(fromUtc: string | null, toUtc: string | null): string | null {
  const minutes = Math.round((time(toUtc) - time(fromUtc)) / MINUTE_MS);
  if (!Number.isFinite(minutes)) return null;
  if (minutes < 1) return 'under 1 min';
  return minutes < 60 ? `${minutes} min` : `${Math.floor(minutes / 60)} h ${minutes % 60} min`;
}

/** "14k", or the number itself below one thousand. */
export function tokenText(tokens: number): string {
  return tokens < 1000 ? String(tokens) : `${Math.round(tokens / 1000).toLocaleString('en-US')}k`;
}

export function startedByText(run: RoundRun): string {
  return run.startedBy.kind === 'schedule' ? 'Schedule' : run.startedBy.name;
}

export function reportsText(run: RoundRun): string {
  return `${run.members.filter(member => member.state === 'written').length} of ${run.members.length}`;
}

/** Why a member did not write. A bare code is no sentence, so it stands behind one. */
export function reasonText(member: RoundRunMember): string {
  const reason = member.reason?.trim();
  if (!reason) return 'No reason was recorded.';
  return /^[a-z0-9]+(?:-[a-z0-9]+)*$/.test(reason) ? `The report could not be written (${reason}).` : reason;
}

/** The day so far against the limit. */
export function tokenBudget(used: number, limit: number): { readonly percent: number; readonly over: boolean; readonly words: string } {
  const over = used > limit;
  return {
    over, percent: limit > 0 ? Math.min(100, used / limit * 100) : over ? 100 : 0,
    words: over ? `${tokenText(used - limit)} above the limit` : `${tokenText(limit - used)} left for another run`,
  };
}

export function membersText(count: number): string {
  return `${counted(count, 'member writes', 'members write')} at the start.`;
}
