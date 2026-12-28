import type { DrawingStyle } from '../models/people-style.model';
import { ANIMALS_IN_CLOTHES } from './animals';
import { BAUHAUS } from './bauhaus';
import { COMIC } from './comic';
import { ENGRAVING } from './engraving';
import { FACETS } from './facets';
import { FLAT } from './flat';
import { HALFTONE } from './halftone';
import { LINE } from './line';
import { PAPER_CUT } from './paper-cut';
import { PIXEL } from './pixel';
import { ROBOT } from './robot';
import { SCREEN_PRINT } from './screen-print';
import { SOFT } from './soft';

/** The thirteen drawing styles, in display order. */
export const DRAWING_STYLES: readonly DrawingStyle[] = [
  FLAT,
  SOFT,
  PAPER_CUT,
  LINE,
  COMIC,
  SCREEN_PRINT,
  BAUHAUS,
  PIXEL,
  FACETS,
  ENGRAVING,
  HALFTONE,
  ROBOT,
  ANIMALS_IN_CLOTHES,
];
