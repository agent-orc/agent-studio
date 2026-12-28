import { localDay, reasonText } from './round-page';
import type { RoundMark, RoundObjections, RoundSource } from './round-record';
import { dayOf, daysBetween } from './round-text';

/** The fields read from `GET /api/projects/{p}/morning-round`. */
export interface RoundDayMember {
  readonly roleId: string;
  readonly instanceId: string | null;
  readonly state: 'written' | 'running' | 'failed' | 'not-staffed';
  readonly reason?: string | null;
  readonly text?: RoundDayText | null;
}

interface RoundFact { readonly id: string; readonly value: string; readonly form: string }

export interface RoundDayText {
  readonly writtenAtUtc: string;
  readonly say: string;
  readonly mark: RoundMark;
  readonly sources: readonly RoundSource[];
  readonly facts: readonly RoundFact[];
  /** A round written before reports were part of it has none. */
  readonly report?: { readonly title?: string | null } | null;
}

/** The newest round; `date` is null while the project has none. */
export interface RoundDay {
  readonly date: string | null;
  readonly members: readonly RoundDayMember[];
  /** Absent while nobody was asked for an objection. */
  readonly objections?: RoundObjections;
}

/** The fields read from `GET /api/projects/{p}/morning-round/settings`. */
export interface RoundSettings {
  readonly enabled: boolean;
  readonly tokenLimit: number;
  readonly nextRunUtc: string | null;
}

interface RoundRunMember {
  readonly instanceId: string;
  readonly roleId: string;
  readonly state: 'waiting' | 'running' | 'written' | 'failed';
}

/** The fields read from `GET /api/projects/{p}/morning-round/runs`. */
export interface RoundRun {
  readonly id: string;
  readonly finishedAtUtc: string | null;
  readonly members: readonly RoundRunMember[];
}

/** The entry of a seat: the one of its member, else the one of its role. */
export function entryOf<T extends { readonly roleId: string; readonly instanceId: string | null }>(
  entries: readonly T[], roleId: string, instanceId: string | null): T | null {
  const own = entries.filter(entry => entry.roleId === roleId);
  return own.find(entry => instanceId !== null && entry.instanceId === instanceId) ?? own[0] ?? null;
}

/** The headline a member wrote, with the values of the facts in place of `{f:<fact id>}`. */
export function headlineOf(text: RoundDayText): string {
  const values = new Map(text.facts.map(fact => [fact.id, fact.value]));
  return (text.report?.title?.trim() || text.say).replace(/\{f:([^}]+)\}/g, (_, id: string) => values.get(id) ?? '');
}

/** When the newest text of a round was written, or null while it has none. */
export function writtenAt(day: RoundDay): Date | null {
  const times = day.members.map(member => Date.parse(member.text?.writtenAtUtc ?? '')).filter(Number.isFinite);
  return times.length ? new Date(Math.max(...times)) : null;
}

/** Whether the newest round is the one of today. */
export function isOfToday(day: RoundDay | null, now: Date): day is RoundDay {
  return !!day?.date && daysBetween(dayOf(day.date), now) === 0;
}

/** Members of a run that are through, written or not. */
export function finishedMembers(run: RoundRun): number {
  return run.members.filter(member => member.state === 'written' || member.state === 'failed').length;
}

/** What the start page says about a round without an objection; null when there is one or nobody was asked yet. */
export function objectionNote(day: RoundDay | null, now: Date): string | null {
  const reason = () => reasonText(day?.objections?.reason);
  switch (day?.objections?.state) {
    case 'none': return day.date === localDay(now) ? 'Nobody objected today.' : 'Nobody objected in this round.';
    case 'skipped': return `Nobody was asked for an objection. ${reason()}`;
    case 'failed': return `No objection, but not every member could answer. ${reason()}`;
    default: return null;
  }
}
