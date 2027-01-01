import { circle, ellipse } from '../../drawing/geometry';
import { ANIMALS } from '../face/options';
import type { FigureContext } from './figure-context';
import { filled, outlined, type Part } from './parts';
import { onBothSides } from './path';

export function animalHead(figure: FigureContext): Part[] {
  const hanging = earShape(figure) === 'hanging';
  return [
    ...(hanging ? [] : ears(figure)),
    filled('head', 'fur', figure.headPath),
    ...(hanging ? ears(figure) : []),
    ...mask(figure),
    ...muzzle(figure),
    ...stripes(figure),
    ...snout(figure),
  ];
}

const earShape = ({ face }: FigureContext) =>
  ANIMALS.find(({ name }) => name === face.animal)?.ears;

function ears(figure: FigureContext): Part[] {
  const both = (path: string) => onBothSides(figure.fit(path));
  switch (earShape(figure)) {
    case 'pointed':
      return [
        filled('ear', 'fur', both('M62 84C56 60 56 38 62 22C76 28 88 40 94 54Z')),
        filled('ear', 'furDark', both('M67 66C64 52 64 42 67 34C75 38 81 46 84 54Z'), 0.7),
      ];
    case 'round':
      return figure.face.animal === 'Panda'
        ? [filled('ear', 'ink', both(circle(68, 52, 16)))]
        : [
            filled('ear', 'fur', both(circle(68, 52, 16))),
            filled('ear', 'furDark', both(circle(68, 52, 8)), 0.7),
          ];
    case 'long':
      return [
        filled('ear', 'fur', both('M76 62C62 40 60 10 70 4C82 2 94 26 96 52Z')),
        filled('ear', 'cheek', both('M79 50C70 36 68 18 73 13C80 14 87 32 88 48Z'), 0.8),
      ];
    case 'feathers':
      return [filled('ear', 'fur', both('M62 78C56 58 56 40 58 28C70 38 86 42 96 44Z'))];
    case 'eyes':
      return [
        filled(
          'ear',
          'fur',
          onBothSides(circle(figure.leftEye, 92, 17)) + onBothSides(circle(74, 60, 16)),
        ),
      ];
    case 'hanging':
      return [
        filled(
          'ear',
          'furDark',
          both('M70 54C52 54 44 78 48 112C54 122 66 116 68 98C70 82 74 70 82 56Z'),
        ),
      ];
    default:
      return [];
  }
}

function mask({ face, fit }: FigureContext): Part[] {
  switch (face.animal) {
    case 'Fox':
    case 'Wolf':
    case 'Cat':
      return [
        filled(
          'mask',
          'furLight',
          fit(
            'M62 100C72 100 84 104 92 112L100 100L108 112C116 104 128 100 138 100C138 132 118 146 100 146C82 146 62 132 62 100Z',
          ),
        ),
      ];
    case 'Owl':
    case 'Penguin':
      return [
        filled(
          'mask',
          'furLight',
          fit(
            onBothSides(ellipse(83, 98, 19, 21)) +
              'M70 108L130 108C130 134 116 144 100 144C84 144 70 134 70 108Z',
          ),
        ),
      ];
    case 'Raccoon':
      return [
        filled(
          'mask',
          'furLight',
          fit('M66 88C80 78 120 78 134 88L134 116C122 142 78 142 66 116Z'),
        ),
        filled(
          'mask',
          'furDark',
          fit(onBothSides('M62 92C72 84 92 88 95 98C94 110 76 114 64 108Z')),
        ),
      ];
    case 'Panda':
      return [
        filled(
          'mask',
          'ink',
          fit(onBothSides('M72 90C80 82 94 88 94 98C92 112 78 116 72 108C68 102 69 94 72 90Z')),
          0.85,
        ),
      ];
    default:
      return [];
  }
}

function muzzle({ face, fit }: FigureContext): Part[] {
  switch (face.animal) {
    case 'Bear':
    case 'Dog':
    case 'Rabbit':
    case 'Panda':
    case 'Frog':
    case 'Tiger':
      return [filled('mask', 'furLight', fit(ellipse(100, 124, 22, 17)))];
    default:
      return [];
  }
}

const stripes = ({ face, fit, detailed }: FigureContext): Part[] =>
  detailed && (face.animal === 'Tiger' || face.animal === 'Cat')
    ? [
        filled(
          'mask',
          'furDark',
          fit(
            'M96 44L104 44L100 62Z' +
              onBothSides('M80 48L88 45L88 62Z') +
              onBothSides('M62 108L76 111L62 115Z'),
          ),
        ),
      ]
    : [];

function snout({ face, fit }: FigureContext): Part[] {
  switch (face.animal) {
    case 'Owl':
    case 'Penguin':
      return [filled('nose', 'beak', fit('M91 106L109 106L100 124Z'))];
    case 'Frog':
      return [filled('nose', 'furDark', fit(onBothSides(circle(95, 112, 1.8))))];
    default:
      return [
        filled('nose', 'ink', fit('M91 110Q100 106 109 110Q107 118 100 120Q93 118 91 110Z')),
        outlined('nose', 'ink', fit('M100 119L100 128'), 2.4),
      ];
  }
}
