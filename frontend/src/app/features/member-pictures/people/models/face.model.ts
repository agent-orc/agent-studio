import type { FACE_FEATURES, FACE_PROPORTIONS } from '../face/options';

type FaceFeatures = {
  readonly [Feature in keyof typeof FACE_FEATURES]: (typeof FACE_FEATURES)[Feature][number];
};
type FaceProportions = Readonly<Record<(typeof FACE_PROPORTIONS)[number], number>>;

/** Who is drawn. A face holds no style, so it stays the same when the style of the team changes. */
export interface Face extends FaceFeatures, FaceProportions {
  /** The colour place in the palette, from 0 to 5. */
  readonly colourPlace: number;
}

/** The stored choice of a face. */
export interface FaceRecipe extends Face {
  readonly set: 'people';
}
