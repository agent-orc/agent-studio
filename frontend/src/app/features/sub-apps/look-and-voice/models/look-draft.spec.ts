import { describe, expect, it } from 'vitest';
import type { MemberPresentation } from '../../../../domain/team/team-presentation';
import { draftKey, hasSuggestions, publishedTeam, setOf, startDraft, voiceOf, withSet, withVersion, type LookMember } from './look-draft';
import { isStored, pictureKey } from './member-picture-choice';

const MEMBERS: LookMember[] = [
  { id: 'a', name: 'Rowan', roleId: 'chief-of-staff', role: 'Chief of staff', place: 0 }, { id: 'b', name: 'Avery', roleId: 'design-lead', role: 'Design lead', place: 1 },
];
const SHA = 'c'.repeat(64);
const stored = {
  line: 'A line', tone: { warmth: 80, directness: 50, scepticism: 50, humour: 50, length: 50, formality: 50, later: 3 }, habit: 'A habit', voice: 'Written by a person.',
  answerLength: { chat: 1, alert: 1 }, portrait: SHA, recipe: { set: 'toys', picture: 'Train', colour: 'Green' }, speech: { voice: 'Of a later version', pitch: 1.1 },
} as MemberPresentation;
const team = (presentation?: MemberPresentation, set?: string) => ({
  members: ['a', 'b'], rights: ['kept'], ...(set ? { presentationStyle: { set } } : {}),
  memberSettings: { b: { attributes: 'kept', ...(presentation ? { presentation } : {}) } },
});
const publish = (definition: ReturnType<typeof team>, draft: ReturnType<typeof startDraft>) => publishedTeam(definition, draft, (_, picture) => isStored(picture) ? picture.stored : 'new');

describe('look draft', () => {
  it('starts with the suggestion of the role, or in the middle for any other role', () => {
    const draft = startDraft(team(), MEMBERS, 'flowers', null);
    expect(draft.members['a']).toMatchObject({ habit: 'Stays calm and names first what stops without the Owner', answerLength: { chat: 2, alert: 1, report: 4 }, speech: { voice: 'Gacrux', rate: 1 } });
    expect(draft.members['b']).toMatchObject({ line: '', habit: '', tone: { warmth: 50, formality: 50 } });
    expect(hasSuggestions(team(), MEMBERS)).toBe(true);
  });

  it('starts with the stored values, and a save keeps every field it does not know', () => {
    const definition = team(stored, 'toys');
    const draft = startDraft(definition, MEMBERS, 'toys', null);
    expect(draft.members['b'].pictures['toys']).toEqual(stored.recipe);
    const saved = publish(definition, draft);
    expect(saved).toMatchObject({ rights: ['kept'], presentationStyle: { set: 'toys' }, memberSettings: { b: { attributes: 'kept', presentation: { ...stored, portrait: 'new' } } } });
    // A team file without a report length means the full report.
    expect(saved.memberSettings.b.presentation).toMatchObject({ answerLength: { report: 4 }, speech: { voice: 'Of a later version', rate: 1, pitch: 1.1 } });
    expect(saved.memberSettings.b.presentation!.answerLength).not.toHaveProperty('round');
    expect(hasSuggestions(saved, MEMBERS)).toBe(false);
  });

  it('keeps a stored picture that it cannot draw, with its recipe', () => {
    const later = { ...stored, recipe: { set: 'toys', picture: 'Of a later version' } };
    const definition = team(later, 'toys');
    const draft = startDraft(definition, MEMBERS, 'toys', null);
    expect(draft.members['b'].pictures['toys']).toEqual({ set: 'toys', stored: SHA });
    expect(publish(definition, draft).memberSettings.b.presentation).toMatchObject({ portrait: SHA, recipe: later.recipe });
  });

  it('gives each member its picture of a set back', () => {
    const start = startDraft(team(), MEMBERS, 'flowers', null);
    const toys = withSet(start, MEMBERS, 'toys', null);
    expect(draftKey(toys)).not.toBe(draftKey(start));
    expect(draftKey(withSet(toys, MEMBERS, 'flowers', null))).toBe(draftKey(start));
  });

  it('writes the style text anew once the tone or the habit changes', () => {
    const member = startDraft(team(stored, 'toys'), MEMBERS, 'toys', null).members['b'];
    expect(voiceOf(member)).toBe('Written by a person.');
    expect(voiceOf({ ...member, line: 'Another line' })).toBe('Written by a person.');
    expect(voiceOf({ ...member, habit: 'Another habit' })).toBe('Tone: warm. Habit: Another habit.');
    expect(voiceOf({ ...member, tone: { ...member.tone, warmth: 0 } })).toBe('Tone: cool. Habit: A habit.');
  });

  it('puts an earlier version over the present team', () => {
    const start = startDraft(team(), MEMBERS, 'flowers', null);
    const draft = withVersion(start, { style: { set: 'toys' }, members: { b: stored, gone: stored } }, team(), MEMBERS, 'toys', null);
    expect(Object.keys(draft.members)).toEqual(['a', 'b']);
    expect(draft.members['b']).toMatchObject({ line: 'A line', pictures: { toys: stored.recipe } });
    expect(draft.members['a'].habit).toBe(start.members['a'].habit);
    expect(pictureKey(draft.members['a'].pictures['flowers'])).toBe(pictureKey(start.members['a'].pictures['flowers']));
  });

  it('takes a member the version does not know from the team file, not from the draft', () => {
    const definition = team(stored, 'toys');
    const start = startDraft(definition, MEMBERS, 'toys', null);
    const edited = withSet({ ...start, members: { ...start.members,
      b: { ...start.members['b'], line: 'Not saved', habit: 'Not saved', speech: { voice: 'Puck', rate: 1.3 }, pictures: { toys: { set: 'toys', picture: 'Robot', colour: 'Blue' } } } } }, MEMBERS, 'flowers', null);
    const draft = withVersion(edited, { style: { set: 'toys' }, members: { a: { line: 'An earlier line' } } }, definition, MEMBERS, 'toys', null);
    expect(draft.members['a'].line).toBe('An earlier line');
    const { pictures, ...values } = draft.members['b'];
    const { pictures: storedPictures, ...storedValues } = start.members['b'];
    expect(values).toEqual(storedValues);
    expect(pictures['toys']).toEqual(storedPictures['toys']);
    expect(pictures['flowers'], 'what was tried out in another set stays').toEqual(edited.members['b'].pictures['flowers']);

    // In another set than the stored one the member has no picture yet.
    const birds = withVersion(edited, { style: { set: 'birds' }, members: {} }, definition, MEMBERS, 'birds', null);
    expect(birds.members['b'].pictures['birds']).toMatchObject({ set: 'birds' });
    expect(birds.members['b'].line).toBe('A line');
    // A version without a style leaves the one of the team file.
    expect(withVersion({ ...edited, baseStyle: null }, { style: null, members: {} }, definition, MEMBERS, 'toys', null).baseStyle).toEqual({ set: 'toys' });
  });

  it('starts anew for a set of a later version', () => {
    const sets = [{ id: 'flowers' }, { id: 'toys' }];
    expect(setOf({ presentationStyle: { set: 'toys' } }, sets)).toBe('toys');
    expect(setOf({ presentationStyle: { set: 'later' } }, sets)).toBe('flowers');
    expect(setOf({}, sets)).toBe('flowers');
  });
});
