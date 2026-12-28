import { beforeAll, describe, expect, it } from 'vitest';
import { loadPeople } from '../../../member-pictures/lazy';
import { alikePairs, drawPicture, firstPicture, inEveryColour, pictureKey, readRecipe, suggestPictures, type People, type Picture } from './member-picture-choice';

const SETS = ['flowers', 'birds', 'animals', 'toys', 'patterns', 'people'];
const owner = (place: number, roleId = 'design-lead') => ({ id: `TMI-${place}`, roleId, place });
let people: People;

beforeAll(async () => { people = await loadPeople(); });

function team(set: string, size: number): Picture[] {
  const pictures: Picture[] = [];
  for (let place = 0; place < size; place++) pictures.push(firstPicture(set, owner(place), pictures, people));
  return pictures;
}

describe('member pictures', () => {
  it.each(SETS)('gives every member of a team of 20 an own picture in %s', set => {
    expect(new Set(team(set, 20).map(pictureKey)).size).toBe(20);
  });

  it.each(SETS)('suggests six pictures that nobody has in %s, and others after Shuffle', set => {
    const [current, ...others] = team(set, 8);
    const rounds = [0, 1, 2].map(round => suggestPictures(set, owner(0), current, others, round, people).map(pictureKey));
    for (const round of rounds) {
      expect(new Set(round).size).toBe(6);
      expect(round.filter(key => [current, ...others].some(picture => pictureKey(picture) === key))).toEqual([]);
    }
    expect(rounds[1]).not.toEqual(rounds[0]);
    expect(rounds[2]).not.toEqual(rounds[1]);
  });

  it('still suggests something when the team uses every subject', () => {
    const [current, ...others] = team('toys', 40);
    const offered = suggestPictures('toys', owner(0), current, others, 0, people).map(pictureKey);
    expect(offered).toHaveLength(6);
    expect(offered.filter(key => others.some(picture => pictureKey(picture) === key))).toEqual([]);
  });

  it.each(SETS)('offers the picture in six colours in %s', set => {
    const [picture] = team(set, 1);
    const colours = inEveryColour(picture, people).map(({ recipe }) => drawPicture(recipe, people.DEFAULT_STYLE, people));
    expect(new Set(colours).size).toBe(6);
    expect(colours).toContain(drawPicture(picture as Parameters<typeof drawPicture>[0], people.DEFAULT_STYLE, people));
    expect(colours.join('')).not.toContain('aria-hidden');
  });

  it('reads only a recipe of the set that it can draw', () => {
    const picture = { set: 'toys', picture: 'Train', colour: 'Green' };
    expect(readRecipe({ ...picture, more: 1 }, 'toys', people)).toEqual(picture);
    expect(readRecipe(picture, 'birds', people)).toBeNull();
    expect(readRecipe({ ...picture, picture: 'Spaceship of a later version' }, 'toys', people)).toBeNull();
    for (const value of [null, undefined, 'toys', { set: 'people' }]) expect(readRecipe(value, 'people', people)).toBeNull();
  });

  it('names pairs that are hard to tell apart', () => {
    const train = { set: 'toys', picture: 'Train', colour: 'Green' };
    expect(alikePairs([train, { ...train, picture: 'Kite' }, { ...train, colour: 'Red' }, { set: 'toys', stored: 'a' }], people.DEFAULT_STYLE, people)).toEqual([[0, 2]]);
    expect(alikePairs([{ set: 'toys', stored: 'a' }, { set: 'toys', stored: 'a' }], people.DEFAULT_STYLE, people)).toEqual([[0, 1]]);
    const [face] = team('people', 1);
    expect(alikePairs([face, train, face], people.DEFAULT_STYLE, people)).toEqual([[0, 2]]);
    const core = ['chief-of-staff', 'release-manager', 'deployment-hosting', 'quality-lead', 'review-lead', 'cost-controller']
      .map((role, place) => firstPicture('people', owner(place, role), [], people));
    expect(alikePairs(core, people.DEFAULT_STYLE, people)).toEqual([]);
  });
});
