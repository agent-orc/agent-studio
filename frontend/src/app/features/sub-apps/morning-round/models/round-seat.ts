import type { RoundFigure } from './round-figures';
import type { RoundRole } from './round-role';
import type { RoundGoal, RoundReport } from './round-team';

/** A part of the page that loads on its own. */
export type Part<T> = { readonly state: 'loading' | 'failed' } | { readonly state: 'ready'; readonly value: T };

export interface RoundMember {
  readonly id: string;
  readonly name: string;
  /** Null inside a ready part: the member has not reported yet. */
  readonly report: Part<RoundReport | null>;
  readonly goals: Part<readonly RoundGoal[]>;
}

/** One place of the round: the role, its figure and the member who holds it, null while nobody does. */
export interface RoundSeat {
  readonly role: RoundRole;
  readonly figure: Part<RoundFigure>;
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
