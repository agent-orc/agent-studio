import type { Face, FaceRecipe } from '../models/face.model';
import { COLOUR_PLACES, FACE_FEATURES, FACE_PROPORTIONS } from './options';

/** The recipe of a face, for storage as JSON. Its keys always have the same order. */
export const faceRecipe = (face: Face): FaceRecipe => ({ set: 'people', ...checkedFace(face) });

/** The face of a stored recipe. Throws a RangeError when the recipe does not describe a face. */
export function faceFromRecipe(recipe: FaceRecipe): Face {
  if (recipe.set !== 'people') throw new RangeError(`Not a recipe of a face: ${recipe.set}`);
  return checkedFace(recipe);
}

/** Copies the parts of a face in a fixed order. Throws a RangeError for a value it cannot draw. */
export function checkedFace(face: Face): Face {
  const checked: Record<string, string | number> = {};
  for (const [feature, choices] of Object.entries(FACE_FEATURES)) {
    const value = face[feature as keyof typeof FACE_FEATURES];
    if (!(choices as readonly string[]).includes(value)) {
      throw new RangeError(`Unknown ${feature}: ${value}`);
    }
    checked[feature] = value;
  }
  for (const proportion of FACE_PROPORTIONS) {
    const value = face[proportion];
    if (!(value >= 0 && value <= 1)) {
      throw new RangeError(`${proportion} is not between 0 and 1: ${value}`);
    }
    checked[proportion] = value;
  }
  const { colourPlace } = face;
  if (!Number.isInteger(colourPlace) || colourPlace < 0 || colourPlace >= COLOUR_PLACES) {
    throw new RangeError(`Unknown colourPlace: ${colourPlace}`);
  }
  checked['colourPlace'] = colourPlace;
  return checked as unknown as Face;
}

/** A text that is the same for equal faces, whatever the order of their keys. */
export const faceKey = (face: Face): string => Object.values(checkedFace(face)).join('|');
