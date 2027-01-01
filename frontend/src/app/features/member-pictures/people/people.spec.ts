import { loadPeople, type Face, type FaceRecipe, type PeopleStyle } from '../lazy';
import {
  COLOUR_PLACES,
  DEFAULT_FACES,
  DEFAULT_STYLE,
  draw,
  FACE_FEATURES,
  FACE_PROPORTIONS,
  faceFromRecipe,
  faceRecipe,
  randomFace,
  STYLE_CHOICES,
  tellApart,
} from './people';

const drawings = STYLE_CHOICES.drawings.map(({ name }) => name);
const faces = Array.from({ length: 50 }, (_, i) => randomFace(`face ${i}`));
const sameForAllSliders = (value: number) => ({
  line: value,
  roundness: value,
  colour: value,
  contrast: value,
  detail: value,
  handDrawn: value,
});
/** Changes palette, background and sliders from face to face. */
const variedStyle = (drawing: PeopleStyle['drawing'], i: number): PeopleStyle => ({
  drawing,
  palette: STYLE_CHOICES.palettes[i % STYLE_CHOICES.palettes.length],
  background: STYLE_CHOICES.backgrounds[i % STYLE_CHOICES.backgrounds.length],
  ...sameForAllSliders([0, 50, 100][i % 3]),
});

describe('people', () => {
  it('offers thirteen drawing styles, twelve palettes, six backgrounds and six sliders', () => {
    expect(new Set(drawings).size).toBe(13);
    expect(new Set(STYLE_CHOICES.palettes).size).toBe(12);
    expect(new Set(STYLE_CHOICES.backgrounds).size).toBe(6);
    expect(new Set(STYLE_CHOICES.sliders).size).toBe(6);
  });

  it.each(drawings)('draws 50 faces in the style %s', (drawing) => {
    const styles = faces.map((_, i) => variedStyle(drawing, i));
    const pictures = faces.map((face, i) => draw(face, styles[i]));
    pictures.forEach((svg, i) => {
      const document = new DOMParser().parseFromString(svg, 'image/svg+xml');
      const root = document.documentElement;
      const elements = new Set([...document.querySelectorAll('*')].map((node) => node.tagName));
      expect(root.tagName, `face ${i}`).toBe('svg');
      expect(root.getAttribute('viewBox'), `face ${i}`).toBe('0 0 200 200');
      expect(
        [...elements].filter((name) => !['svg', 'g', 'rect', 'path'].includes(name)),
        `face ${i}`,
      ).toEqual([]);
      expect(root.querySelectorAll('path').length, `face ${i}`).toBeGreaterThan(5);
      expect(svg, `face ${i}`).not.toMatch(/NaN|undefined|Infinity/);
      expect(new TextEncoder().encode(svg).length, `face ${i}`).toBeLessThanOrEqual(32 * 1024);
    });
    expect(new Set(pictures).size).toBe(50);
    const again = [...faces.keys()].reverse().map((i) => draw(faces[i], styles[i]));
    expect(again.reverse()).toEqual(pictures);
  });

  it('keeps the features of all faces when the style changes', () => {
    const team = faces.slice(0, 12).map((face) => Object.freeze({ ...face }));
    const recipes = team.map((face) => JSON.stringify(faceRecipe(face)));
    const first = team.map((face) => draw(face, DEFAULT_STYLE));
    for (const drawing of drawings.slice(1)) {
      const pictures = team.map((face) => draw(face, { ...DEFAULT_STYLE, drawing }));
      pictures.forEach((picture, i) => expect(picture, drawing).not.toBe(first[i]));
      expect(team.map((face) => JSON.stringify(faceRecipe(face)))).toEqual(recipes);
    }
    expect(team.map((face) => draw(face, DEFAULT_STYLE))).toEqual(first);
  });

  it('draws the same picture whatever the order of the keys of a face', () => {
    const face = { ...faces[0] };
    const reordered = Object.fromEntries(Object.entries(face).reverse()) as unknown as Face;
    for (const style of [
      { ...DEFAULT_STYLE, handDrawn: 80 },
      { ...DEFAULT_STYLE, drawing: 'Facets' } as const,
    ]) {
      expect(draw(reordered, style)).toBe(draw(face, style));
    }
  });

  it('gives a face only to the six core roles', () => {
    expect(Object.keys(DEFAULT_FACES)).toEqual([
      'chief-of-staff',
      'release-manager',
      'deployment-hosting',
      'quality-lead',
      'review-lead',
      'cost-controller',
    ]);
  });

  it('refuses styles it does not know', () => {
    const change = (value: object) => () => draw(faces[0], { ...DEFAULT_STYLE, ...value });
    expect(change({ drawing: 'Oil' })).toThrow(new RangeError('Unknown drawing: Oil'));
    expect(change({ palette: 'Rainbow' })).toThrow(new RangeError('Unknown palette: Rainbow'));
    expect(change({ background: 'Sky' })).toThrow(new RangeError('Unknown background: Sky'));
    expect(change({ detail: 101 })).toThrow(RangeError);
    expect(change({ line: NaN })).toThrow(RangeError);
  });

  it('loads as a part of its own', async () => {
    const people = await loadPeople();
    expect(people.draw(faces[0], people.DEFAULT_STYLE)).toBe(draw(faces[0], DEFAULT_STYLE));
  });
});

describe('recipe of a face', () => {
  it('gives the same face after it was stored as JSON', () => {
    for (const face of [...faces, ...Object.values(DEFAULT_FACES)]) {
      const stored = JSON.parse(JSON.stringify(faceRecipe(face))) as FaceRecipe;
      expect(stored.set).toBe('people');
      expect(faceFromRecipe(stored)).toEqual(face);
    }
  });

  it('refuses a recipe that does not describe a face', () => {
    const change = (value: object) => () =>
      faceFromRecipe({ ...faceRecipe(faces[0]), ...value } as FaceRecipe);
    expect(change({ set: 'toys' })).toThrow(new RangeError('Not a recipe of a face: toys'));
    expect(change({ hair: 'Mohawk' })).toThrow(new RangeError('Unknown hair: Mohawk'));
    expect(change({ chin: 1.5 })).toThrow(RangeError);
    expect(change({ width: undefined })).toThrow(RangeError);
    expect(change({ colourPlace: COLOUR_PLACES })).toThrow(RangeError);
  });
});

describe('random face', () => {
  const near = DEFAULT_FACES['quality-lead'];
  const changed = (face: Face) =>
    (Object.keys(near) as (keyof Face)[]).filter((feature) => face[feature] !== near[feature]);

  it('gives the same face for the same seed', () => {
    expect(randomFace('a')).toEqual(randomFace('a'));
    expect(randomFace('a', { near })).toEqual(randomFace('a', { near }));
    expect(randomFace('a')).not.toEqual(randomFace('b'));
  });

  it('reaches every choice when it is free', () => {
    const many = Array.from({ length: 600 }, (_, i) => randomFace(`free ${i}`));
    for (const [feature, choices] of Object.entries(FACE_FEATURES)) {
      const reached = new Set(many.map((face) => face[feature as keyof typeof FACE_FEATURES]));
      expect(reached.size, feature).toBe(choices.length);
    }
    expect(new Set(many.map(({ colourPlace }) => colourPlace)).size).toBe(COLOUR_PLACES);
  });

  it('stays near to a given face', () => {
    const features = Object.keys(FACE_FEATURES) as (keyof Face)[];
    for (let i = 0; i < 100; i++) {
      const face = randomFace(`near ${i}`, { near, spread: 0.2 });
      for (const proportion of FACE_PROPORTIONS) {
        expect(Math.abs(face[proportion] - near[proportion])).toBeLessThanOrEqual(0.2);
      }
      expect(changed(face).filter((name) => features.includes(name)).length).toBeLessThan(9);
    }
    expect(randomFace('none', { near, spread: 0 })).toEqual(near);
  });

  it('keeps what the Owner chose', () => {
    const keep = ['skin', 'hair', 'beard', 'colourPlace', 'chin'] as const;
    for (let i = 0; i < 100; i++) {
      const face = randomFace(`keep ${i}`, { near, spread: 1, keep });
      expect(changed(face).filter((feature) => keep.some((kept) => kept === feature))).toEqual([]);
    }
  });
});

describe('telling a team apart', () => {
  const team = Object.values(DEFAULT_FACES);

  it('measures every pair, the most similar one first', () => {
    const distances = tellApart(team, DEFAULT_STYLE);
    expect(new Set(distances.map(({ pair }) => pair.join())).size).toBe(15);
    expect(distances.every(({ pair: [first, second] }) => first < second)).toBe(true);
    const values = distances.map(({ distance }) => distance);
    expect(values).toEqual([...values].sort((a, b) => a - b));
    expect(values[0]).toBeGreaterThan(1);
  });

  it('gives 0 for the same face and more for a different one', () => {
    const [first, second] = team;
    const other = { ...first, hairColour: 'Copper' } as const;
    const distances = tellApart([first, second, first, other], DEFAULT_STYLE);
    expect(distances[0]).toEqual({ pair: [0, 2], distance: 0, redGreenWeakDistance: 0 });
    const between = (a: number, b: number) =>
      distances.find(({ pair }) => pair[0] === a && pair[1] === b)?.distance ?? NaN;
    expect(between(0, 3)).toBeGreaterThan(0);
    expect(between(0, 1)).toBeGreaterThan(between(0, 3));
  });

  it('gives a smaller distance for a red-green colour weakness', () => {
    for (const { distance, redGreenWeakDistance } of tellApart(team, DEFAULT_STYLE)) {
      expect(redGreenWeakDistance).toBeLessThan(distance);
    }
  });
});
