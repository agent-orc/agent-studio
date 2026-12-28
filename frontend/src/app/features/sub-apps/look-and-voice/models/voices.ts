import type { RoundRoleId } from '../../../../domain/morning-round/round-roles';

/** The 30 voices of Google in five groups, by how they sound. The server accepts these names. */
export const VOICE_GROUPS = [
  { name: 'Calm', voices: ['Achernar', 'Callirrhoe', 'Enceladus', 'Sulafat', 'Umbriel', 'Vindemiatrix'] },
  { name: 'Clear', voices: ['Charon', 'Erinome', 'Iapetus', 'Rasalgethi', 'Sadaltager', 'Schedar'] },
  { name: 'Firm', voices: ['Algenib', 'Alnilam', 'Gacrux', 'Kore', 'Orus', 'Pulcherrima'] },
  { name: 'Lively', voices: ['Aoede', 'Autonoe', 'Fenrir', 'Laomedeia', 'Leda', 'Puck', 'Sadachbia', 'Zephyr'] },
  { name: 'Friendly', voices: ['Achird', 'Algieba', 'Despina', 'Zubenelgenubi'] },
] as const;

/** Speeds to choose from; 1 is normal. */
export const SPEEDS = [0.9, 1, 1.15, 1.3] as const;

/** The first voice is the one the server gives the role; no voice stands with two roles. */
const SUGGESTED: Readonly<Record<RoundRoleId, readonly string[]>> = {
  'chief-of-staff': ['Gacrux', 'Sadaltager', 'Enceladus'],
  'release-manager': ['Fenrir', 'Puck', 'Zephyr'],
  'deployment-hosting': ['Algenib', 'Alnilam', 'Umbriel'],
  'quality-lead': ['Kore', 'Orus', 'Erinome'],
  'review-lead': ['Sulafat', 'Achird', 'Vindemiatrix'],
  'cost-controller': ['Schedar', 'Iapetus', 'Rasalgethi'],
};
const OTHER_ROLE = 'Charon';
/** For the members outside the round, two each. */
const OTHERS = ['Achernar', 'Despina', 'Pulcherrima', 'Aoede', 'Callirrhoe', 'Algieba', 'Leda', 'Zubenelgenubi', 'Autonoe', 'Laomedeia', 'Sadachbia'];

/** "firm"; empty for a voice of a later version. */
export function soundOf(voice: string): string {
  return VOICE_GROUPS.find(group => (group.voices as readonly string[]).includes(voice))?.name.toLowerCase() ?? '';
}

/** The voice a role speaks with until the team file names another one. */
export function roleVoice(roleId: string): string {
  return suggestedVoices(roleId, 0)[0];
}

/** Three voices for a member; `place` is its place in the team. */
export function suggestedVoices(roleId: string, place: number): readonly string[] {
  const at = place * 2 % OTHERS.length;
  return SUGGESTED[roleId as RoundRoleId] ?? [OTHER_ROLE, OTHERS[at], OTHERS[(at + 1) % OTHERS.length]];
}
