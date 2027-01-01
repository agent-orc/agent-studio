import { portraitOf as rolePortrait } from '../../../../domain/morning-round/round-roles';
import type { LiveFigure } from './round-figures';
import type { RoundRole } from './round-role';
import type { RoundReport } from './round-team';

/** A part of the page that loads on its own. */
export type Part<T> = { readonly state: 'loading' | 'failed' } | { readonly state: 'ready'; readonly value: T };

export interface RoundMember {
  readonly id: string;
  readonly name: string;
  /** Line and picture from the team file; null without one. */
  readonly line: string | null;
  readonly portraitUrl: string | null;
  /** Null inside a ready part: the member has not reported yet. */
  readonly report: Part<RoundReport | null>;
}

/** One place of the round: the role, its figure and the member who holds it, null while nobody does. */
export interface RoundSeat {
  readonly role: RoundRole;
  readonly figure: Part<LiveFigure>;
  readonly member: Part<RoundMember | null>;
}

/** A seat with the address of its page. */
export interface RoundStop {
  readonly seat: RoundSeat;
  readonly href: string;
  readonly current: boolean;
  /** Questions on the page that still need an answer. */
  readonly open: number;
}

/** The value of a part that arrived, else null. */
export function ready<T>(part: Part<T>): T | null {
  return part.state === 'ready' ? part.value : null;
}

export function notStaffed(seat: RoundSeat): boolean {
  return seat.member.state === 'ready' && seat.member.value === null;
}

/** "Casey, Release manager", or the role alone while its member is not known. */
export function seatLabel(seat: RoundSeat): string {
  const member = ready(seat.member);
  return member ? `${member.name}, ${seat.role.title}` : notStaffed(seat) ? `${seat.role.title}, not staffed` : seat.role.title;
}

/** The picture the team file sets for the member, else the drawing of the role. Both are only shown through `<img>`. */
export function portraitOf(seat: RoundSeat): string {
  return ready(seat.member)?.portraitUrl ?? rolePortrait(seat.role);
}

/** The line under the name: the member's own one, else the line of the role. */
export function lineOf(seat: RoundSeat): string {
  return ready(seat.member)?.line ?? seat.role.line;
}
