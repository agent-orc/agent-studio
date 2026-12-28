import { faceShapes } from './drawing/face-shapes';
import { rgbToLab } from './drawing/oklab';
import { rasterise } from './drawing/raster';
import type { PictureShape } from '../models/member-picture.model';
import type { Face } from './models/face.model';
import type { PeopleStyle } from './models/people-style.model';

/** How far apart two members of a team look. */
export interface PictureDistance {
  /** The places of the two pictures in the team. */
  readonly pair: readonly [first: number, second: number];
  /** 0 for equal pictures. A larger number is easier to tell apart. */
  readonly distance: number;
  /** The same measure for a person with a red-green colour weakness. */
  readonly redGreenWeakDistance: number;
}

/** About the size of a picture in the chat. */
const SIZE = 32;
/** A red-green colour weakness leaves about a fifth of the difference between red and green. */
const RED_GREEN_WEAK_SHARE = 0.2;

/**
 * Measures how well the pictures of a team can be told apart at the size of the chat.
 * Returns every pair of faces, the most similar pair first.
 */
export function tellApart(team: readonly Face[], style: PeopleStyle): readonly PictureDistance[] {
  return tellPicturesApart(team.map((face) => faceShapes(face, style)));
}

/** The same measure for pictures of any set, given as their shapes. */
export function tellPicturesApart(
  team: readonly (readonly PictureShape[])[],
): readonly PictureDistance[] {
  const pictures = team.map(labPixels);
  return pictures
    .flatMap((picture, first) =>
      pictures.slice(first + 1).map(
        (other, offset): PictureDistance => ({
          pair: [first, first + 1 + offset],
          distance: meanDistance(picture, other, 1),
          redGreenWeakDistance: meanDistance(picture, other, RED_GREEN_WEAK_SHARE),
        }),
      ),
    )
    .sort((a, b) => a.distance - b.distance);
}

function labPixels(shapes: readonly PictureShape[]): Float32Array {
  const pixels = rasterise(shapes, SIZE);
  const lab = new Float32Array(pixels.length);
  for (let at = 0; at < pixels.length; at += 3) {
    lab.set(rgbToLab(pixels[at], pixels[at + 1], pixels[at + 2]), at);
  }
  return lab;
}

function meanDistance(a: Float32Array, b: Float32Array, redGreenShare: number): number {
  let sum = 0;
  for (let at = 0; at < a.length; at += 3) {
    sum += Math.hypot(
      a[at] - b[at],
      (a[at + 1] - b[at + 1]) * redGreenShare,
      a[at + 2] - b[at + 2],
    );
  }
  return (sum / (SIZE * SIZE)) * 100;
}
