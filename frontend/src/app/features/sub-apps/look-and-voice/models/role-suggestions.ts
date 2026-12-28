import type { MemberAnswerLength, MemberTone } from '../../../../domain/team/team-presentation';
import type { RoundRoleId } from '../../../../domain/morning-round/round-roles';

/** What a member without stored values starts with. */
export interface VoiceSuggestion {
  readonly line: string;
  readonly tone: MemberTone;
  readonly habit: string;
}

const EVEN: MemberTone = { warmth: 50, directness: 50, scepticism: 50, humour: 50, length: 50, formality: 50 };

/** What a slider cannot say, such as "impatient with queues", stands in the habit. */
const SUGGESTIONS: Readonly<Record<RoundRoleId, VoiceSuggestion>> = {
  'chief-of-staff': {
    line: 'Orders what reaches the Owner and leaves the rest out.',
    tone: { ...EVEN, humour: 75, length: 15 },
    habit: 'Stays calm and names first what stops without the Owner',
  },
  'release-manager': {
    line: 'Counts deploys and never switches anything red.',
    tone: { ...EVEN, warmth: 75, directness: 75 },
    habit: 'Lively and concrete; says at once when something is red',
  },
  'deployment-hosting': {
    line: 'Knows every server by name.',
    tone: { ...EVEN, directness: 80, formality: 25 },
    habit: 'Down to earth; admits own mistakes',
  },
  'quality-lead': {
    line: 'Objects when a proof is missing, also to colleagues.',
    tone: { ...EVEN, scepticism: 85 },
    habit: 'Precise; separates proof from assumption',
  },
  'review-lead': {
    line: 'Measures waiting time.',
    tone: { ...EVEN, warmth: 70 },
    habit: 'Impatient with queues, friendly to people; counts in hours per card',
  },
  'cost-controller': {
    line: 'Says what is measured and what is calculated.',
    tone: { ...EVEN, length: 15 },
    habit: 'Exact; the number first, then whether it is good',
  },
};

export function voiceSuggestion(roleId: string): VoiceSuggestion {
  return SUGGESTIONS[roleId as RoundRoleId] ?? { line: '', tone: EVEN, habit: '' };
}

/** Short in the chat, one line in an alert, a full report, and the round decides for itself. */
export const SUGGESTED_LENGTH: MemberAnswerLength & { readonly report: number } = { chat: 2, alert: 1, report: 4 };
