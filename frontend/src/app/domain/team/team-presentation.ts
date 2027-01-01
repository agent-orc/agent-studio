import { withRouteSegment } from '../../core/navigation/url-hash.util';

/**
 * Look and voice in a team file (AGT-5549, `docs/system/contracts/team-definition.md`).
 * A field this version does not know stays in the object, so a save keeps it.
 */
interface TeamPeopleStyle {
  readonly family?: string;
  readonly palette?: string;
  readonly background?: string;
  readonly stroke?: number;
  readonly round?: number;
  readonly colour?: number;
  readonly contrast?: number;
  readonly detail?: number;
  readonly rough?: number;
}

export interface TeamPresentationStyle {
  readonly set: string;
  readonly people?: TeamPeopleStyle;
}

/** The sliders of the tone, 0 to 100 each. */
export interface MemberTone {
  readonly warmth: number;
  readonly directness: number;
  readonly scepticism: number;
  readonly humour: number;
  readonly length: number;
  readonly formality: number;
}

/** 1 (one line) to 4 (full). Without a value the round decides, and a report is full. */
export interface MemberAnswerLength {
  readonly chat: number;
  readonly alert: number;
  readonly round?: number;
  readonly report?: number;
}

/** The voice of the spoken round, by its name at Google, and its speed. */
interface MemberSpeech {
  readonly voice?: string;
  readonly rate?: number;
}

export interface MemberPresentation {
  readonly line?: string;
  readonly tone?: Partial<MemberTone>;
  readonly habit?: string;
  readonly voice?: string;
  readonly answerLength?: MemberAnswerLength;
  readonly portrait?: string;
  readonly recipe?: unknown;
  readonly speech?: MemberSpeech;
}

/** The part of a team file this page and the Team page read. */
export interface TeamLook {
  readonly presentationStyle?: TeamPresentationStyle | null;
  readonly memberSettings?: Readonly<Record<string, { readonly presentation?: MemberPresentation }>> | null;
}

/** The picture sets, in display order. */
export const PICTURE_SETS = [
  { id: 'flowers', label: 'Flowers' },
  { id: 'birds', label: 'Birds' },
  { id: 'animals', label: 'Animals' },
  { id: 'toys', label: 'Toys' },
  { id: 'patterns', label: 'Patterns' },
  { id: 'people', label: 'People' },
] as const;

export const ANSWER_LENGTHS = [
  { value: 1, label: 'One line' },
  { value: 2, label: 'Short' },
  { value: 3, label: 'Normal' },
  { value: 4, label: 'Full' },
] as const;

/** "Flowers · Short": the picture set of the team and the answer length of the member in the chat. */
export function lookSummary(team: TeamLook, member: string): string {
  const set = PICTURE_SETS.find(entry => entry.id === team.presentationStyle?.set);
  const length = ANSWER_LENGTHS.find(entry => entry.value === team.memberSettings?.[member]?.presentation?.answerLength?.chat);
  return [set?.label, length?.label].filter(Boolean).join(' · ') || 'Not chosen yet';
}

/** The address of the page "Look and voice" for a team, named by the id of its project or workspace. */
export function lookHref(team: string, member?: string): string {
  return withRouteSegment(window.location.hash, ['/apps/look-and-voice', ...[team, member].filter(part => part !== undefined).map(encodeURIComponent)].join('/'));
}
