import { ROUND_ROLE_TITLES, portraitOf } from '../../../domain/morning-round/round-roles';

const STATES = ['ready', 'off', 'no-key', 'limit', 'preparing', 'none'] as const;
export type SpeechState = (typeof STATES)[number];

export interface SpeechPart {
  readonly text: string;
  /** Length at normal speed. */
  readonly seconds: number;
  /** Loudness from 0 to 100, evenly spread over the part. */
  readonly levels: readonly number[];
  readonly url: string;
}

/** What one member says, in up to four parts. */
export interface SpeechMember {
  readonly instanceId: string;
  readonly roleId: string;
  readonly voice: string;
  /** Speed of the voice; 1 is normal. */
  readonly rate: number;
  /** Number of parts the person chose for this member; null lets the time decide. */
  readonly fixedParts: 1 | 2 | 3 | 4 | null;
  readonly parts: readonly SpeechPart[];
}

/** `GET /api/projects/{project}/morning-round/speech`. */
export interface RoundSpeech {
  readonly state: SpeechState;
  readonly members: readonly SpeechMember[];
}

const ORDER: readonly string[] = ROUND_ROLE_TITLES.map(role => role.id);

function place(member: SpeechMember): number {
  const index = ORDER.indexOf(member.roleId);
  return index < 0 ? ORDER.length : index;
}

/** The answer in the order of the round. An answer of another shape is a failed read. */
export function readSpeech(answer: RoundSpeech): RoundSpeech {
  if (!STATES.includes(answer?.state) || !Array.isArray(answer.members)) throw new Error('The answer is not a spoken round.');
  // Without a part there is nothing to show or to play.
  const members = answer.members.filter(member => member.parts?.length)
    .map(member => ({ ...member, rate: member.rate > 0 ? member.rate : 1 }))
    .sort((a, b) => place(a) - place(b));
  return { state: answer.state === 'ready' && !members.length ? 'none' : answer.state, members };
}

export interface SpeakerRole {
  readonly title: string;
  readonly portrait: string | null;
}

/** Title and portrait of a role; a role outside the six has no portrait. */
export function speakerRole(roleId: string): SpeakerRole {
  const role = ROUND_ROLE_TITLES.find(entry => entry.id === roleId);
  return role ? { title: role.title, portrait: portraitOf(role) } : { title: roleId, portrait: null };
}
