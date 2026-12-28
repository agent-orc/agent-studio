import { ellipse } from '../../drawing/geometry';
import { fill, line } from '../../drawing/shapes';
import { backgroundShapes } from '../drawing/background';
import { figureParts } from '../drawing/figure';
import { isFilled } from '../drawing/parts';
import type { DrawFace, DrawingStyle } from '../models/people-style.model';

const draw: DrawFace = (face, style, colours) => {
  const softer = {
    ...style,
    roundness: Math.min(100, style.roundness + 45),
    detail: Math.max(45, style.detail),
  };
  const rounder = { ...face, chin: face.chin * 0.5, width: Math.min(1, face.width + 0.35) };
  const figure = figureParts(rounder, softer).flatMap((part) => {
    if (!isFilled(part)) {
      return [line(part.path, colours[part.line], part.width * 1.15, part.opacity)];
    }
    const colour = colours[part.fill];
    const shapes = [fill(part.path, colour, part.opacity)];
    // An outline in the same colour rounds the corners.
    if (part.area === 'hair' || part.area === 'clothes') {
      shapes.push(line(part.path, colour, 3 + style.line / 25));
    }
    if (part.area === 'head') shapes.push(fill(ellipse(82, 70, 16, 9), '#ffffff', 0.22));
    return shapes;
  });
  return [
    ...backgroundShapes(style.background, colours),
    fill(ellipse(104, 196, 92, 40), colours.backgroundDark, 0.5),
    ...figure,
  ];
};

export const SOFT: DrawingStyle = {
  name: 'Soft',
  description: 'Round heads, shadows and rosy cheeks.',
  draw,
  canBeHandDrawn: true,
};
