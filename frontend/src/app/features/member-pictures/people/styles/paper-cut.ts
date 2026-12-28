import { fill, line } from '../../drawing/shapes';
import { backgroundShapes } from '../drawing/background';
import { figureParts } from '../drawing/figure';
import { isFilled, type PartArea } from '../drawing/parts';
import { mapPoints } from '../drawing/path';
import type { DrawFace, DrawingStyle } from '../models/people-style.model';

const WITHOUT_SHADOW = new Set<PartArea>(['eye', 'glint', 'teeth', 'cheek', 'nose']);

const draw: DrawFace = (face, style, colours) => {
  const height = 2 + style.line / 25;
  const shadow = (path: string) => mapPoints(path, (x, y) => [x + height * 0.7, y + height]);
  const parts = figureParts(face, { ...style, detail: Math.min(style.detail, 40) });
  return [
    ...backgroundShapes(style.background, colours),
    ...parts.flatMap((part) => {
      if (!isFilled(part)) {
        return [line(part.path, colours[part.line], part.width, part.opacity)];
      }
      const paper = fill(part.path, colours[part.fill], part.opacity);
      return WITHOUT_SHADOW.has(part.area) || part.opacity
        ? [paper]
        : [fill(shadow(part.path), colours.ink, 0.2), paper];
    }),
  ];
};

export const PAPER_CUT: DrawingStyle = {
  name: 'Paper cut',
  description: 'Layers of paper with a shadow.',
  draw,
  canBeHandDrawn: true,
};
