import { randomFromText } from '../../drawing/geometry';
import type { Face } from '../models/face.model';
import { COLOUR_PLACES, FACE_FEATURES, FACE_PROPORTIONS } from './options';

export interface RandomFaceOptions {
  /** The face to stay near to. Without it the whole face comes from the seed. */
  readonly near?: Face;
  /** The share of features that may change when `near` is given, from 0 to 1. */
  readonly spread?: number;
  /** Features that the Owner chose. They keep the value they have in `near`. */
  readonly keep?: readonly (keyof Face)[];
}

const FEATURE_NAMES = Object.keys(FACE_FEATURES) as (keyof typeof FACE_FEATURES)[];
const NATURAL_HAIR_COLOURS = FACE_FEATURES.hairColour.slice(0, 8);

/** Returns a face from a seed. The same seed and options always give the same face. */
export function randomFace(
  seed: string,
  { near, spread = 0.3, keep = [] }: RandomFaceOptions = {},
): Face {
  const random = randomFromText(seed);
  const pick = <T>(items: readonly T[]): T => items[Math.floor(random() * items.length)];
  const share = near ? Math.min(1, Math.max(0, spread)) : 1;
  const kept = new Set(near ? keep : []);
  const changes = (feature: keyof Face, chance: number) => !kept.has(feature) && random() < chance;

  const face: Record<string, string | number> = { ...near };
  for (const feature of FEATURE_NAMES) {
    if (changes(feature, share)) face[feature] = pick<string>(FACE_FEATURES[feature]);
  }
  // Beards, glasses and dyed hair would otherwise be far more common than in a real team.
  if (changes('beard', share * 0.5)) face['beard'] = 'None';
  if (changes('glasses', share * 0.35)) face['glasses'] = 'None';
  const dyed = !NATURAL_HAIR_COLOURS.some((colour) => colour === face['hairColour']);
  if (dyed && changes('hairColour', share * 0.6)) face['hairColour'] = pick(NATURAL_HAIR_COLOURS);
  if (changes('colourPlace', near ? share * 0.5 : 1)) {
    face['colourPlace'] = Math.floor(random() * COLOUR_PLACES);
  }
  for (const proportion of FACE_PROPORTIONS) {
    if (kept.has(proportion)) continue;
    const start = near ? near[proportion] : 0.5;
    face[proportion] = Math.min(1, Math.max(0, start + (random() - 0.5) * 2 * share));
  }
  return face as unknown as Face;
}
