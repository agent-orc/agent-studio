/** The five tones of one colour choice. Every picture draws with them. */
export interface PictureColour {
  readonly name: string;
  readonly background: string;
  readonly main: string;
  readonly accent: string;
  readonly dark: string;
  readonly light: string;
}

/** One SVG path, filled, stroked or both. */
export interface PictureShape {
  readonly path: string;
  readonly fill?: string;
  readonly stroke?: string;
  readonly strokeWidth?: number;
  readonly opacity?: number;
  /** Ends a stroke at its last point instead of rounding it. */
  readonly flatEnds?: boolean;
  /** Draws without smoothing, so that neighbouring squares leave no gap. */
  readonly sharpEdges?: boolean;
}

export interface MemberPicture {
  readonly name: string;
  readonly shapes: (colour: PictureColour) => readonly PictureShape[];
}

/** The stored choice of a picture: the names of the set, the picture and the colour. */
export interface MemberPictureRecipe {
  readonly set: string;
  readonly picture: string;
  readonly colour: string;
}
