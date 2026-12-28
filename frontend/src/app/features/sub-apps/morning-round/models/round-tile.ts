import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { RoundBoardMember, RoundWidget } from '../../../report-widgets';
import { portraitOf as rolePortrait } from '../../../../domain/morning-round/round-roles';
import { entryOf, headlineOf, type RoundDay, type RoundRun } from './round-day';
import type { RoundRole } from './round-role';
import { notStaffed, portraitOf, ready, type RoundSeat } from './round-seat';
import { daysBetween, dayOf, reportDay } from './round-text';

/** What one tile of the round shows. */
export interface RoundTile {
  readonly role: RoundRole;
  readonly name: string;
  /** The member whose spoken text the tile offers; null while nobody holds the role or the member writes. */
  readonly instanceId: string | null;
  readonly absent: boolean;
  /** The picture of the member, else the drawing of the role. */
  readonly portrait: string;
  /** The sentence of the member; null while there is none. */
  readonly headline: string | null;
  /** The one short line about the state. */
  readonly line: { readonly label: string; readonly tone: StatusTone } | null;
  /** The member writes, or waits for its turn; the tile then shows nothing else. */
  readonly writing: 'writing' | 'waits' | null;
  /** Null while the figure loads. */
  readonly widget: RoundWidget | null;
  readonly deadline: string | null;
}

export interface RoundTileFacts {
  readonly day: RoundDay | null;
  /** The run that is not finished. */
  readonly run: RoundRun | null;
  readonly board: readonly RoundBoardMember[] | null;
  readonly deadline: string | null;
  readonly now: Date;
}

/** A reason of the server as words: a bare code such as `limit-reached` loses its hyphens, a sentence its full stop. */
function plainReason(reason: string): string {
  const text = reason.trim().replace(/\.$/, '');
  return /^[a-z0-9]+(-[a-z0-9]+)+$/.test(text) ? text.replaceAll('-', ' ') : text;
}

/** The live figure of the role in the form of a widget, for a server that has no board. */
function liveWidget({ role, figure }: RoundSeat, now: Date): RoundWidget | null {
  if (figure.state === 'loading') return null;
  const value = ready(figure);
  return {
    id: role.figure, name: role.figureLabel, sentence: '', source: { label: role.title, route: '' },
    headline: value ? {
      value: `${value.value} ${value.unit}`.trim(), words: role.figureLabel, compare: value.note,
      judgement: value.tone === 'warning' ? 'watch' : value.tone === 'danger' ? 'worse' : 'same',
    } : { value: 'Not available', words: `${role.figureLabel}. Studio could not read it.`, compare: '', judgement: 'same' },
    chart: null, asOfUtc: now.toISOString(), state: 'ready',
  };
}

export function roundTile(seat: RoundSeat, { day, run, board, deadline, now }: RoundTileFacts): RoundTile {
  const { role } = seat;
  const member = ready(seat.member);
  const written = day ? entryOf(day.members, role.id, member?.id ?? null) : null;
  const ofToday = !!day?.date && daysBetween(dayOf(day.date), now) === 0;
  const today = ofToday ? written : null;
  const absent = today ? today.state === 'not-staffed' : notStaffed(seat);
  const turn = run ? entryOf(run.members, role.id, member?.id ?? null)?.state : today?.state;
  const chosen = board ? entryOf(board, role.id, member?.id ?? null) : null;
  const writing = turn === 'running' ? 'writing' : turn === 'waiting' ? 'waits' : null;
  const tile = {
    role, absent, deadline, writing, name: absent || !member ? role.title : member.name,
    instanceId: absent || writing ? null : member?.id ?? null,
    portrait: absent ? rolePortrait(role) : portraitOf(seat),
    widget: chosen?.widgets.find(widget => widget.id === chosen.overview) ?? chosen?.widgets[0] ?? liveWidget(seat, now),
  } as const;
  if (absent) return { ...tile, headline: null, line: { label: 'Not staffed', tone: 'neutral' } };

  const report = member && ready(member.report);
  const text = written?.state === 'written' ? written.text : null;
  const headline = text ? headlineOf(text) : report?.sentence ?? null;
  const from = text ? dayOf(day!.date!) : report ? new Date(report.publishedAtUtc) : null;
  if (today?.state === 'failed') {
    return { ...tile, headline, line: { label: `No report today: ${plainReason(today.reason ?? '') || 'the reason is not known'}`, tone: 'warning' } };
  }
  const old = from && reportDay(from, now);
  if (old) return { ...tile, headline, line: { label: old, tone: 'neutral' } };
  if (headline !== null) return { ...tile, headline, line: null };
  const unread = seat.member.state === 'failed' ? 'The team could not be read' : member?.report.state === 'failed' ? 'The report could not be read' : null;
  const loading = seat.member.state === 'loading' || member?.report.state === 'loading';
  return { ...tile, headline, line: loading ? null : { label: unread ?? 'No report yet', tone: 'neutral' } };
}
