import type { PictureShape } from '../../models/member-picture.model';
import type { RoleColours } from '../drawing/role-colours';
import type { Face } from './face.model';

/** The six sliders of a style, each from 0 to 100. */
interface StyleSliders {
  readonly line: number;
  readonly roundness: number;
  readonly colour: number;
  readonly contrast: number;
  readonly detail: number;
  readonly handDrawn: number;
}

/** How a team is drawn. One style fits every face. */
export interface PeopleStyle extends StyleSliders {
  readonly drawing: DrawingName;
  readonly palette: string;
  readonly background: BackgroundName;
}

type DrawingName =
  | 'Flat'
  | 'Soft'
  | 'Paper cut'
  | 'Line'
  | 'Comic'
  | 'Screen print'
  | 'Bauhaus'
  | 'Pixel'
  | 'Facets'
  | 'Engraving'
  | 'Halftone'
  | 'Robot'
  | 'Animals';

export type BackgroundName = 'Plain' | 'Circle' | 'Arch' | 'Stripes' | 'Dots' | 'None';

/** Draws a face with its background, from back to front. */
export type DrawFace = (
  face: Face,
  style: PeopleStyle,
  colours: RoleColours,
) => readonly PictureShape[];

export interface DrawingStyle {
  readonly name: DrawingName;
  readonly description: string;
  readonly draw: DrawFace;
  /** False when small moves of the points would break the drawing. */
  readonly canBeHandDrawn: boolean;
}
