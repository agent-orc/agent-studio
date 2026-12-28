import { fill, line } from '../../drawing/shapes';
import { backgroundShapes } from '../drawing/background';
import { figureParts } from '../drawing/figure';
import { isFilled, type FilledPart, type PartArea } from '../drawing/parts';
import type { DrawFace, DrawingStyle } from '../models/people-style.model';

const WITHOUT_OUTLINE = new Set<PartArea>(['glint', 'teeth', 'cheek']);
const THIN_OUTLINE = new Set<PartArea>(['eye', 'nose']);
const INKED_LINES = new Set<PartArea>(['nose', 'mouth', 'brow']);

const hasOutline = ({ area, fill: role, opacity }: FilledPart): boolean =>
  !opacity &&
  !WITHOUT_OUTLINE.has(area) &&
  role !== 'freckle' &&
  !(area === 'eye' && role !== 'white');

const draw: DrawFace = (face, style, colours) => {
  const width = 2.6 + style.line / 18;
  const parts = figureParts(face, { ...style, detail: Math.max(style.detail, 41) });
  return [
    ...backgroundShapes(style.background === 'Plain' ? 'Dots' : style.background, colours),
    ...parts.flatMap((part) => {
      if (!isFilled(part)) {
        const inked = INKED_LINES.has(part.area) && part.line !== 'lipLight';
        const colour = inked ? colours.ink : colours[part.line];
        return [line(part.path, colour, Math.max(part.width, width))];
      }
      const area = fill(part.path, colours[part.fill], part.opacity);
      if (!hasOutline(part)) return [area];
      const outline = line(part.path, colours.ink, width * (THIN_OUTLINE.has(part.area) ? 1 : 2));
      return part.area === 'clothes'
        ? [outline, area, line(part.path, colours.ink, width * 0.7)]
        : [outline, area];
    }),
  ];
};

export const COMIC: DrawingStyle = {
  name: 'Comic',
  description: 'Thick outlines, dots and rich colours.',
  draw,
  canBeHandDrawn: true,
};
