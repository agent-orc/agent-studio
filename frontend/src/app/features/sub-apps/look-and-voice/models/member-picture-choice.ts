import { drawRecipe, loadPeople, memberPictureColours, memberPictureSets, type Face, type FaceRecipe, type MemberPictureRecipe, type PeopleStyle } from '../../../member-pictures/lazy';

/** The set `people`, loaded when it is opened. */
export type People = Awaited<ReturnType<typeof loadPeople>>;
export type PictureRecipe = MemberPictureRecipe | FaceRecipe;
/** A stored picture that has no recipe this version can draw; it is shown and kept as it is. */
export interface StoredPicture {
  readonly set: string;
  readonly stored: string;
}
export type Picture = PictureRecipe | StoredPicture;
/** Who a picture is for; `place` is the position in the team. */
export interface PictureOwner {
  readonly id: string;
  readonly roleId: string;
  readonly place: number;
}

const SUGGESTIONS = 6;
/** Below this distance two faces look alike at the size of the chat; the six core faces are at least 5 apart in every style. */
const ALIKE = 4;

export const isStored = (picture: Picture): picture is StoredPicture => 'stored' in picture;
const isFace = (picture: Picture): picture is FaceRecipe => picture.set === 'people' && !isStored(picture);
export const pictureKey = (picture: Picture): string => JSON.stringify(picture);
const samePicture = (a: Picture | undefined, b: Picture): boolean => a !== undefined && pictureKey(a) === pictureKey(b);

function loaded(people: People | null): People {
  if (!people) throw new Error('The set people is not loaded.');
  return people;
}

/** The SVG text in the form the server stores: it accepts no attribute that only helps inline markup. */
export function drawPicture(recipe: PictureRecipe, style: PeopleStyle, people: People | null): string {
  const svg = isFace(recipe) ? loaded(people).draw(loaded(people).faceFromRecipe(recipe), style) : drawRecipe(recipe as MemberPictureRecipe);
  return svg.replace(' aria-hidden="true"', '');
}

/** The recipe of a team file when it belongs to the set and can still be drawn, else null. */
export function readRecipe(value: unknown, set: string, people: People | null): PictureRecipe | null {
  if (typeof value !== 'object' || value === null || (value as Picture).set !== set) return null;
  try {
    if (set === 'people') return loaded(people).faceRecipe(value as FaceRecipe);
    const { picture, colour } = value as MemberPictureRecipe;
    const recipe: MemberPictureRecipe = { set, picture, colour };
    drawRecipe(recipe);
    return recipe;
  } catch { return null; }
}

const names = (set: string): readonly string[] => memberPictureSets.find(entry => entry.set === set)?.pictures ?? [];

/** The picture a member starts with in a set: a core role its own face, everybody else one that nobody in `taken` has. */
export function firstPicture(set: string, owner: PictureOwner, taken: readonly Picture[], people: People | null): PictureRecipe {
  if (set === 'people') {
    const { DEFAULT_FACES, faceRecipe, randomFace } = loaded(people);
    const own = (DEFAULT_FACES as Readonly<Record<string, Face>>)[owner.roleId];
    if (own && !taken.some(other => samePicture(other, faceRecipe(own)))) return faceRecipe(own);
    return faceRecipe(randomFace(owner.id));
  }
  const pictures = names(set);
  const recipe = (step: number): MemberPictureRecipe => ({
    set, picture: pictures[step % pictures.length], colour: memberPictureColours[(step + Math.floor(step / pictures.length)) % memberPictureColours.length],
  });
  const steps = Array.from({ length: pictures.length * memberPictureColours.length }, (_, step) => recipe(owner.place + step));
  return steps.find(step => !taken.some(other => pictureName(other) === step.picture))
    ?? steps.find(step => !taken.some(other => samePicture(other, step))) ?? steps[0];
}

const pictureName = (picture: Picture): string | null => isStored(picture) || isFace(picture) ? null : (picture as MemberPictureRecipe).picture;

/**
 * Six pictures to choose from; every `round` ("Shuffle") gives others. None is one that somebody
 * in `others` has. In a set of drawings, one whose subject nobody has comes first.
 */
export function suggestPictures(set: string, owner: PictureOwner, current: Picture, others: readonly Picture[], round: number, people: People | null): readonly PictureRecipe[] {
  const taken = new Set([current, ...others].map(pictureKey));
  const chosen: PictureRecipe[] = [];
  const offer = (recipe: PictureRecipe) => {
    const key = pictureKey(recipe);
    if (chosen.length >= SUGGESTIONS || taken.has(key)) return;
    taken.add(key);
    chosen.push(recipe);
  };
  if (set === 'people') {
    const { faceFromRecipe, faceRecipe, randomFace } = loaded(people);
    const near = isFace(current) ? faceFromRecipe(current) : undefined;
    // The first half stays near to the face the member has.
    for (let step = 0; chosen.length < SUGGESTIONS && step < 60; step++) {
      offer(faceRecipe(randomFace(`${owner.id}:${round}:${step}`, step < SUGGESTIONS / 2 ? { near, spread: 0.4 } : {})));
    }
    return chosen;
  }
  const colours = memberPictureColours;
  const own = Math.max(0, isStored(current) ? 0 : colours.indexOf((current as MemberPictureRecipe).colour));
  const used = new Set([current, ...others].map(pictureName));
  const free = names(set).filter(picture => !used.has(picture));
  free.forEach((_, step) => offer({
    set, picture: free[(step + round * SUGGESTIONS) % free.length], colour: colours[(own + round * (step + 1)) % colours.length],
  }));
  // A large team uses every subject: the same one in a colour nobody has.
  for (const colour of colours) for (const picture of names(set)) offer({ set, picture, colour });
  return chosen;
}

/** The same picture in each of the six colours; none for a stored picture, whose drawing is not known. */
export function inEveryColour(picture: Picture, people: People | null): readonly { readonly name: string; readonly recipe: PictureRecipe }[] {
  if (isStored(picture)) return [];
  if (!isFace(picture)) return memberPictureColours.map(name => ({ name, recipe: { ...(picture as MemberPictureRecipe), colour: name } }));
  return Array.from({ length: loaded(people).COLOUR_PLACES }, (_, colourPlace) => ({ name: `Colour ${colourPlace + 1}`, recipe: { ...picture, colourPlace } }));
}

/** The pairs of a team that are hard to tell apart, by place. */
export function alikePairs(pictures: readonly Picture[], style: PeopleStyle, people: People | null): readonly (readonly [number, number])[] {
  const pairs: (readonly [number, number])[] = [];
  const faces: { readonly at: number; readonly face: Face }[] = [];
  pictures.forEach((picture, at) => {
    if (isFace(picture)) faces.push({ at, face: loaded(people).faceFromRecipe(picture) });
    else pictures.slice(at + 1).forEach((other, offset) => {
      const name = pictureName(picture);
      if (name === null ? samePicture(other, picture) : name === pictureName(other)) pairs.push([at, at + 1 + offset]);
    });
  });
  if (faces.length > 1) {
    for (const { pair: [first, second], redGreenWeakDistance } of loaded(people).tellApart(faces.map(({ face }) => face), style)) {
      if (redGreenWeakDistance >= ALIKE) continue;
      pairs.push([faces[first].at, faces[second].at]);
    }
  }
  return pairs;
}
