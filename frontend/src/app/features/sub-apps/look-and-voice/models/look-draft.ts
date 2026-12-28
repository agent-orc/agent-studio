import type { MemberAnswerLength, MemberPresentation, MemberTone, TeamLook, TeamPresentationStyle } from '../../../../domain/team/team-presentation';
import type { PeopleStyle } from '../../../member-pictures/lazy';
import { firstPicture, isStored, readRecipe, type People, type Picture, type PictureOwner } from './member-picture-choice';
import { SUGGESTED_LENGTH, voiceSuggestion } from './role-suggestions';
import { oneLine, presentationStyleText } from './style-text';

/** The team file with everything else in it, which a save leaves as it is. */
export interface LookDefinition extends TeamLook {
  readonly members: readonly string[];
}

export interface LookMember extends PictureOwner {
  readonly name: string;
  readonly role: string;
}

export interface MemberDraft {
  /** The presentation the draft started from; fields this page does not show stay as they are in it. */
  readonly base: MemberPresentation;
  readonly line: string;
  readonly tone: MemberTone;
  readonly habit: string;
  readonly answerLength: MemberAnswerLength;
  /** The picture per set, so that a member gets its own back when the set changes again. */
  readonly pictures: Readonly<Record<string, Picture>>;
}

export interface LookDraft {
  readonly baseStyle: TeamPresentationStyle | null;
  readonly set: string;
  /** Null until the set People was open. */
  readonly people: PeopleStyle | null;
  readonly members: Readonly<Record<string, MemberDraft>>;
}

const DEFAULT_SET = 'flowers';
const VOICE = ['line', 'tone', 'habit', 'voice', 'answerLength'] as const;
const EVEN = voiceSuggestion('').tone;

const hasVoice = (stored: MemberPresentation) => VOICE.some(field => stored[field] !== undefined);
const presentationOf = (team: TeamLook, member: string): MemberPresentation => team.memberSettings?.[member]?.presentation ?? {};
/** The set of the team file; a set of a later version is unknown here and starts anew. */
export function setOf(team: TeamLook, sets: readonly { readonly id: string }[]): string {
  const set = team.presentationStyle?.set;
  return sets.some(entry => entry.id === set) ? set! : DEFAULT_SET;
}

function memberDraft(stored: MemberPresentation, member: LookMember): Omit<MemberDraft, 'pictures'> {
  const start = hasVoice(stored) ? { line: stored.line ?? '', tone: { ...EVEN, ...stored.tone }, habit: stored.habit ?? '' } : voiceSuggestion(member.roleId);
  return { base: stored, ...start, answerLength: stored.answerLength ?? SUGGESTED_LENGTH };
}

/** The stored picture of a set: from its recipe, else the file itself; null without one. */
function storedPicture(stored: MemberPresentation, set: string, people: People | null): Picture | null {
  return readRecipe(stored.recipe, set, people) ?? (stored.portrait ? { set, stored: stored.portrait } : null);
}

function peopleStyleOf(style: TeamPresentationStyle | null | undefined, people: People): PeopleStyle {
  const { family, palette, background, stroke, round, colour, contrast, detail, rough } = style?.people ?? {};
  const { drawings, palettes, backgrounds } = people.STYLE_CHOICES;
  const known = people.DEFAULT_STYLE;
  return {
    drawing: drawings.find(({ name }) => name === family)?.name ?? known.drawing,
    palette: palettes.find(name => name === palette) ?? known.palette,
    background: backgrounds.find(name => name === background) ?? known.background,
    line: stroke ?? known.line, roundness: round ?? known.roundness, colour: colour ?? known.colour,
    contrast: contrast ?? known.contrast, detail: detail ?? known.detail, handDrawn: rough ?? known.handDrawn,
  };
}

/** The draft the page starts with: the stored values, and suggestions where the team file has none. */
export function startDraft(team: TeamLook, members: readonly LookMember[], set: string, people: People | null): LookDraft {
  const sameSet = team.presentationStyle?.set === set;
  const drafts = Object.fromEntries(members.map(member => {
    const stored = presentationOf(team, member.id);
    const picture = sameSet || !team.presentationStyle ? storedPicture(stored, set, people) : null;
    return [member.id, { ...memberDraft(stored, member), pictures: picture ? { [set]: picture } : {} }];
  }));
  return withSet({ baseStyle: team.presentationStyle ?? null, set, people: null, members: drafts }, members, set, people);
}

/** The whole team in another set. A member that had a picture in it gets that one back. */
export function withSet(draft: LookDraft, members: readonly LookMember[], set: string, people: People | null): LookDraft {
  const taken: Picture[] = Object.values(draft.members).flatMap(member => member.pictures[set] ?? []);
  const next = { ...draft.members };
  for (const member of members) {
    if (next[member.id].pictures[set]) continue;
    const picture = firstPicture(set, member, taken, people);
    taken.push(picture);
    next[member.id] = { ...next[member.id], pictures: { ...next[member.id].pictures, [set]: picture } };
  }
  return { ...draft, set, people: draft.people ?? (set === 'people' && people ? peopleStyleOf(draft.baseStyle, people) : null), members: next };
}

/**
 * An earlier version as a draft over the present team. A member that the version does not know keeps
 * what the draft has, and the pictures of the other sets stay too.
 */
export function withVersion(draft: LookDraft, version: { readonly style: TeamPresentationStyle | null; readonly members: Readonly<Record<string, MemberPresentation>> },
  members: readonly LookMember[], set: string, people: People | null): LookDraft {
  const next = { ...draft.members };
  for (const member of members) {
    const stored = version.members[member.id];
    if (!stored) continue;
    const { [set]: _, ...pictures } = next[member.id].pictures;
    const picture = storedPicture(stored, set, people);
    next[member.id] = { ...memberDraft(stored, member), pictures: picture ? { ...pictures, [set]: picture } : pictures };
  }
  const baseStyle = version.style ?? draft.baseStyle;
  const style = set === 'people' && people && version.style ? peopleStyleOf(version.style, people) : draft.people;
  return withSet({ ...draft, baseStyle, people: style, members: next }, members, set, people);
}

/** The style text of the draft. One the team file has beside an untouched tone and habit stays, also when a person wrote it. */
export function voiceOf(member: MemberDraft): string {
  const { base } = member;
  const untouched = base.voice !== undefined && oneLine(member.habit) === (base.habit ?? '')
    && (Object.keys(EVEN) as (keyof MemberTone)[]).every(key => member.tone[key] === (base.tone?.[key] ?? EVEN[key]));
  return untouched ? base.voice! : presentationStyleText(member.tone, member.habit);
}

function presentation(member: MemberDraft, set: string, portrait: string): MemberPresentation {
  const { line: _line, habit: _habit, voice: _voice, recipe: storedRecipe, answerLength, ...kept } = member.base;
  const picture = member.pictures[set];
  const [line, habit, voice] = [oneLine(member.line), oneLine(member.habit), voiceOf(member)];
  const { round: _round, ...lengths } = answerLength ?? SUGGESTED_LENGTH;
  const { chat, alert, round } = member.answerLength;
  const recipe = isStored(picture) ? storedRecipe : picture;
  return {
    ...kept, tone: { ...member.base.tone, ...member.tone }, answerLength: { ...lengths, chat, alert, ...(round ? { round } : {}) }, portrait,
    ...(line ? { line } : {}), ...(habit ? { habit } : {}), ...(voice ? { voice } : {}), ...(recipe === undefined ? {} : { recipe }),
  };
}

function styleOf({ baseStyle, set, people }: LookDraft): TeamPresentationStyle {
  if (set !== 'people' || !people) return { ...baseStyle, set };
  const { drawing, palette, background, line, roundness, colour, contrast, detail, handDrawn } = people;
  return { ...baseStyle, set, people: { ...baseStyle?.people, family: drawing, palette, background, stroke: line, round: roundness, colour, contrast, detail, rough: handDrawn } };
}

/** The team file with the draft in it. `portrait` names the stored file of a member's picture. */
export function publishedTeam<T extends LookDefinition>(team: T, draft: LookDraft, portrait: (member: string, picture: Picture) => string): T {
  const settings = { ...team.memberSettings };
  for (const [id, member] of Object.entries(draft.members)) {
    settings[id] = { ...settings[id], presentation: presentation(member, draft.set, portrait(id, member.pictures[draft.set])) };
  }
  return { ...team, presentationStyle: styleOf(draft), memberSettings: settings };
}

/** Equal for drafts that a save would store alike. */
export function draftKey(draft: LookDraft): string {
  return JSON.stringify(publishedTeam({ members: [] }, draft, (_, picture) => JSON.stringify(picture)));
}

/** True while the page shows a suggestion that the team file does not have yet. */
export function hasSuggestions(team: TeamLook, members: readonly LookMember[]): boolean {
  return !team.presentationStyle || members.some(({ id }) => {
    const stored = presentationOf(team, id);
    return !stored.portrait || !stored.answerLength || !hasVoice(stored);
  });
}
