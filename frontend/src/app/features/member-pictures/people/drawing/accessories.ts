import { circle } from '../../drawing/geometry';
import type { FigureContext } from './figure-context';
import { filled, outlined, type Part } from './parts';
import { block, onBothSides } from './path';

export function glasses(figure: FigureContext): Part[] {
  const { face, headWidth, leftEye: x, rightEye, eyeLine: y } = figure;
  const lenses = onBothSides(lens(face.glasses, x, y));
  const bridge =
    `M${x + 13} ${y - 2}Q100 ${y - 5} ${rightEye - 13} ${y - 2}` +
    onBothSides(`M${x - 13} ${y - 3}L${100 - headWidth - 2} ${y - 5}`);
  switch (face.glasses) {
    case 'None':
      return [];
    case 'Dark':
      return [filled('glasses', 'frame', lenses), outlined('glasses', 'frame', bridge, 3.4)];
    case 'Half rim':
      return [outlined('glasses', 'frame', lenses, 4), outlined('glasses', 'frame', bridge, 3.4)];
    case 'Round':
    case 'Square':
    case 'Cat eye':
      return [outlined('glasses', 'frame', lenses, 3.6), outlined('glasses', 'frame', bridge, 3.4)];
  }
}

function lens(glassesName: FigureContext['face']['glasses'], x: number, y: number): string {
  switch (glassesName) {
    case 'Round':
      return circle(x, y, 13);
    case 'Cat eye':
      return `M${x - 13} ${y - 9}L${x + 13} ${y - 7}Q${x + 13} ${y + 11} ${x} ${y + 11}Q${x - 12} ${y + 11} ${x - 13} ${y - 9}Z`;
    case 'Half rim':
      return `M${x - 13} ${y + 1}L${x - 13} ${y - 9}L${x + 13} ${y - 9}L${x + 13} ${y + 1}`;
    default:
      return block(x - 13.5, y - 10, 27, 20, 5);
  }
}

/** Extras that the head covers in part: scarf, necklace and badge. */
export function extraBehindHead({ face }: FigureContext): Part[] {
  switch (face.extra) {
    case 'Scarf':
      return [
        filled('extra', 'accent', 'M74 150C84 164 116 164 126 150L132 164C118 182 82 182 68 164Z'),
        filled('extra', 'accentDark', 'M108 170L124 166L130 198L112 200Z'),
      ];
    case 'Necklace':
      return [
        outlined('extra', 'gold', 'M80 160C84 184 116 184 120 160', 2.4),
        filled('extra', 'gold', circle(100, 180, 4.5)),
      ];
    case 'Badge':
      return [
        outlined('extra', 'accent', 'M80 158L98 186L102 186L120 158', 2.6),
        filled('extra', 'light', block(89, 180, 22, 20, 3)),
        filled('extra', 'accent', block(93, 185, 14, 4, 1)),
      ];
    default:
      return [];
  }
}

const FRECKLES = [
  [76, 109],
  [81, 113],
  [87, 110],
  [113, 110],
  [119, 113],
  [124, 109],
] as const;

/** Extras that lie over the head. */
export function extraInFront({ face, isAnimal, headWidth, fit }: FigureContext): Part[] {
  const left = 100 - headWidth;
  const right = 100 + headWidth;
  switch (face.extra) {
    case 'Headset':
      return [
        outlined('extra', 'device', fit('M58 96C52 50 74 24 100 24C126 24 148 50 142 96'), 5),
        filled(
          'extra',
          'device',
          block(left - 10, 86, 13, 25, 6) + block(right - 3, 86, 13, 25, 6),
        ),
        outlined('extra', 'device', `M${left - 4} 108C${left} 128 82 132 88 131`, 3),
        filled('extra', 'accent', circle(89, 131, 4)),
      ];
    case 'Earrings':
      return isAnimal ? [] : [filled('extra', 'gold', onBothSides(circle(left - 2, 117, 3.8)))];
    case 'Freckles':
      return isAnimal
        ? []
        : [filled('extra', 'freckle', FRECKLES.map(([x, y]) => circle(x, y, 1.6)).join(''))];
    case 'Headphones':
      return [
        outlined('extra', 'device', onBothSides('M66 158C58 176 66 192 74 196'), 7),
        filled('extra', 'device', onBothSides(block(62, 176, 20, 28, 8))),
      ];
    case 'Pencil':
      return [
        outlined('extra', 'gold', `M${right - 4} 92L${right + 18} 74`, 5),
        outlined('extra', 'ink', `M${right + 18} 74L${right + 21} 71.5`, 4),
      ];
    default:
      return [];
  }
}
