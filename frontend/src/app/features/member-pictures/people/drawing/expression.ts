import { circle, ellipse } from '../../drawing/geometry';
import type { FigureContext } from './figure-context';
import { filled, outlined, type Part } from './parts';
import { mapPoints, mirrored } from './path';

export const eyes = (figure: FigureContext): Part[] => [
  ...eye(figure, figure.leftEye),
  ...eye(figure, figure.rightEye),
];

function eye(figure: FigureContext, x: number): Part[] {
  const { face, isAnimal, detailed, eyeLine: y, eyeSize: size } = figure;
  const parts: Part[] = [];
  const glint = (path: string) => (detailed ? [filled('glint', 'white', path)] : []);
  if (isAnimal && face.animal === 'Penguin')
    parts.push(filled('eye', 'white', circle(x, y, 9 * size)));
  switch (face.eyes) {
    case 'Dots':
      parts.push(
        filled('eye', 'ink', ellipse(x, y, 4.2 * size, 5 * size)),
        ...glint(circle(x + 1.6, y - 1.8, 1.4)),
      );
      break;
    case 'Big':
      parts.push(
        filled('eye', 'white', ellipse(x, y, 8 * size, 8.6 * size)),
        filled('eye', 'iris', circle(x, y, 5 * size)),
        filled('eye', 'ink', circle(x, y, 2.8 * size)),
        ...glint(circle(x + 2, y - 2.4, 1.6)),
      );
      break;
    case 'Almond': {
      const lid = `M${x - 9} ${y + 1}Q${x} ${y - 9} ${x + 9} ${y - 1}`;
      parts.push(
        filled('eye', 'white', `${lid}Q${x} ${y + 7} ${x - 9} ${y + 1}Z`),
        filled('eye', 'iris', circle(x, y - 0.6, 4.2 * size)),
        filled('eye', 'ink', circle(x, y - 0.6, 2.2 * size)),
        outlined('eye', 'ink', lid, 2.4),
      );
      break;
    }
    case 'Laughing':
      parts.push(outlined('eye', 'ink', `M${x - 7} ${y + 2}Q${x} ${y - 8} ${x + 7} ${y + 2}`, 3.6));
      break;
    case 'Narrow':
      parts.push(
        outlined('eye', 'ink', `M${x - 8} ${y - 2}L${x + 8} ${y - 2}`, 3),
        filled('eye', 'ink', circle(x, y + 0.6, 3.6 * size)),
      );
      break;
    case 'Tired': {
      const left = x - 8 * size;
      const right = x + 8 * size;
      const top = y - 11 * size;
      parts.push(
        filled('eye', 'white', circle(x, y, 7.4 * size)),
        filled('eye', 'ink', circle(x, y + 1.4, 3.6 * size)),
        filled(
          'eye',
          isAnimal ? 'fur' : 'skinShade',
          `M${left} ${y - 0.5}C${left} ${top} ${right} ${top} ${right} ${y - 0.5}Z`,
        ),
      );
      break;
    }
  }
  return parts;
}

export function nose({ face, fit }: FigureContext): Part {
  const drawn = (path: string) => outlined('nose', 'skinShade', fit(path), 3);
  const solid = (path: string) => filled('nose', 'skinShade', fit(path));
  switch (face.nose) {
    case 'Hook':
      return drawn('M100 100C99 107 96 111 98 113C100 114.5 103 114 104 113');
    case 'Line':
      return drawn('M101 98L97 112L103 112');
    case 'Button':
      return solid(ellipse(100, 110, 5.5, 4.2));
    case 'Wedge':
      return solid('M101 96L108 113L95 113Z');
    case 'Wide':
      return drawn('M92 111Q95 115 100 113Q105 115 108 111');
  }
}

const BROW_WIDTHS = { Arched: 4, Flat: 4, Strong: 6.5, Angular: 4.6, Fine: 2.4 } as const;
const BROW_ARCHES = { Arched: -4, Flat: 0, Strong: 0, Angular: -5, Fine: -4 } as const;

export function brows({ face, isAnimal, leftEye }: FigureContext): Part[] {
  if (isAnimal && face.animal === 'Owl') return [];
  const slope = (face.sternness - 0.5) * 6;
  const y = face.eyes === 'Big' ? 80 : 84;
  const middle = y + BROW_ARCHES[face.brows];
  const brow = (lift: number) => {
    const inner = `${leftEye + 8} ${y + slope - lift}`;
    return face.brows === 'Angular'
      ? `M${leftEye - 8} ${y - slope + 1 - lift}L${leftEye - 1} ${middle - lift}L${inner}`
      : `M${leftEye - 8} ${y - slope - lift}Q${leftEye} ${middle - lift} ${inner}`;
  };
  const colour = isAnimal ? 'furDark' : 'brow';
  const width = BROW_WIDTHS[face.brows];
  return [
    outlined('brow', colour, brow(0), width),
    outlined('brow', colour, mirrored(brow(face.mouth === 'Crooked' ? 4 : 0)), width),
  ];
}

export function mouth({ face, isAnimal, fit }: FigureContext): Part[] {
  if (isAnimal && (face.animal === 'Owl' || face.animal === 'Penguin')) return [];
  const place = (path: string) =>
    fit(isAnimal ? mapPoints(path, (x, y) => [100 + (x - 100) * 0.8, y + 6]) : path);
  const lip = face.beard === 'Full beard' && !isAnimal ? 'lipLight' : 'lip';
  const lips = (path: string, width = 3.6) => outlined('mouth', lip, place(path), width);
  switch (face.mouth) {
    case 'Smile':
      return [lips('M86 124C93 131 107 131 114 124')];
    case 'Laugh':
      return [
        filled(
          'mouth',
          'throat',
          place('M83 121L117 121C115 134 108 138 100 138C92 138 85 134 83 121Z'),
        ),
        filled(
          'teeth',
          'white',
          place('M85 121L115 121C114.5 126 113 127 112 127L88 127C87 127 85.5 126 85 121Z'),
        ),
      ];
    case 'Crooked':
      return [lips('M87 127C95 128 106 127 113 121')];
    case 'Straight':
      return [lips('M88 126L112 126')];
    case 'Open':
      return [filled('mouth', 'throat', place(ellipse(100, 127, 6.5, 7)))];
    case 'Strict':
      return [lips('M88 129Q100 122 112 129')];
    case 'Smirk':
      return [lips('M89 125Q100 130 112 122', 3.4), lips('M114 118Q117 121 114 125', 2.2)];
  }
}
