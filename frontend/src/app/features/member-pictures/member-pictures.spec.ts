import {
  draw,
  drawRecipe,
  memberPictureColours,
  memberPictureSets,
  type MemberPictureRecipe,
} from './lazy';

const pictures = memberPictureSets.flatMap(({ set, pictures: names }) =>
  names.map((picture) => ({ set, picture })),
);
const recipes: MemberPictureRecipe[] = pictures.flatMap((picture) =>
  memberPictureColours.map((colour) => ({ ...picture, colour })),
);
const label = ({ set, picture, colour }: MemberPictureRecipe) => `${set}/${picture}/${colour}`;

describe('member pictures', () => {
  it('offers five sets of twelve pictures in six colours', () => {
    expect(memberPictureSets.map(({ set, pictures: names }) => [set, new Set(names).size])).toEqual(
      [
        ['flowers', 12],
        ['birds', 12],
        ['animals', 12],
        ['toys', 12],
        ['patterns', 12],
      ],
    );
    expect(memberPictureColours).toEqual(['Blue', 'Orange', 'Green', 'Red', 'Teal', 'Violet']);
    expect(recipes).toHaveLength(360);
  });

  it('names the birds and the animals', () => {
    const names = (set: string) => memberPictureSets.find((entry) => entry.set === set)?.pictures;
    expect(names('birds')).toEqual([
      'Pelican',
      'Toucan',
      'Flamingo',
      'Owl',
      'Penguin',
      'Parrot',
      'Hummingbird',
      'Puffin',
      'Rooster',
      'Peacock',
      'Swan',
      'Kiwi',
    ]);
    expect(names('animals')).toEqual([
      'Fox',
      'Panda',
      'Elephant',
      'Lion',
      'Frog',
      'Turtle',
      'Whale',
      'Octopus',
      'Hedgehog',
      'Giraffe',
      'Koala',
      'Rabbit',
    ]);
  });

  it('draws well-formed SVG with only the allowed elements and at most 32 KB', () => {
    for (const recipe of recipes) {
      const svg = drawRecipe(recipe);
      const document = new DOMParser().parseFromString(svg, 'image/svg+xml');
      const root = document.documentElement;
      const elements = new Set([...document.querySelectorAll('*')].map((node) => node.tagName));

      expect(root.tagName, label(recipe)).toBe('svg');
      expect(root.getAttribute('viewBox'), label(recipe)).toBe('0 0 200 200');
      expect(
        [...elements].filter((name) => !['svg', 'g', 'rect', 'path'].includes(name)),
        label(recipe),
      ).toEqual([]);
      expect(root.querySelectorAll('path').length, label(recipe)).toBeGreaterThan(0);
      expect(svg, label(recipe)).not.toMatch(/NaN|undefined|Infinity/);
      expect(new TextEncoder().encode(svg).length, label(recipe)).toBeLessThanOrEqual(32 * 1024);
    }
  });

  it('gives the same text for the same input, in any order', () => {
    const first = recipes.map(drawRecipe);
    const second = [...recipes].reverse().map(drawRecipe).reverse();
    expect(second).toEqual(first);
  });

  it('draws 60 different pictures, each different in every colour', () => {
    for (const colour of memberPictureColours) {
      const shapes = pictures.map(({ set, picture }) => draw(set, picture, colour));
      expect(new Set(shapes).size, colour).toBe(60);
    }
    expect(new Set(recipes.map(drawRecipe)).size).toBe(360);
  });

  it('draws from a recipe that was stored as JSON', () => {
    const stored = JSON.parse(
      '{ "set": "toys", "picture": "Spinning top", "colour": "Teal" }',
    ) as MemberPictureRecipe;
    expect(drawRecipe(stored)).toBe(draw('toys', 'Spinning top', 'Teal'));
  });

  it('refuses names it does not know', () => {
    expect(() => draw('people', 'Rose', 'Blue')).toThrow(new RangeError('Unknown set: people'));
    expect(() => draw('toys', 'Rose', 'Blue')).toThrow(
      new RangeError('Unknown picture in toys: Rose'),
    );
    expect(() => draw('flowers', 'Rose', 'Pink')).toThrow(new RangeError('Unknown colour: Pink'));
  });
});
