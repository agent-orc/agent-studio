import type { RoundRole } from '../../models/round-role';
import { portraitOf, ready, type RoundSeat } from '../../models/round-seat';

/** A role of the round as the cards show it. */
export interface SetupPerson {
  readonly role: RoundRole;
  /** Null while nobody holds the role, or while the team is not known. */
  readonly name: string | null;
  readonly memberId: string | null;
  /** The picture of the member, else the drawing of the role. */
  readonly picture: string;
}

export function personOf(seat: RoundSeat): SetupPerson {
  const member = ready(seat.member);
  return { role: seat.role, name: member?.name ?? null, memberId: member?.id ?? null, picture: portraitOf(seat) };
}

/** "Casey (Release manager)", or the role alone. */
export function personLabel(person: SetupPerson): string {
  return person.name ? `${person.name} (${person.role.title})` : person.role.title;
}
