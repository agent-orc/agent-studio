import type { ColourRole } from './role-colours';

/** The place of a part in the picture. Styles draw some areas in their own way. */
export type PartArea =
  | 'beard'
  | 'brow'
  | 'cheek'
  | 'clothes'
  | 'ear'
  | 'extra'
  | 'eye'
  | 'glasses'
  | 'glint'
  | 'hair'
  | 'head'
  | 'mask'
  | 'mouth'
  | 'neck'
  | 'nose'
  | 'shade'
  | 'teeth';

interface PartBase {
  readonly area: PartArea;
  readonly path: string;
  readonly opacity?: number;
}
export interface FilledPart extends PartBase {
  readonly fill: ColourRole;
}
export interface LinePart extends PartBase {
  readonly line: ColourRole;
  readonly width: number;
}

/** A part of a figure. It names the role of its colour, and the style decides how it looks. */
export type Part = FilledPart | LinePart;

export const isFilled = (part: Part): part is FilledPart => 'fill' in part;

export const filled = (
  area: PartArea,
  fill: ColourRole,
  path: string,
  opacity?: number,
): FilledPart => ({ area, fill, path, opacity });

export const outlined = (
  area: PartArea,
  line: ColourRole,
  path: string,
  width: number,
  opacity?: number,
): LinePart => ({ area, line, path, width, opacity });
