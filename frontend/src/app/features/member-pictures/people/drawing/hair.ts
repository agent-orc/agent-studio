import { circle, ellipse } from '../../drawing/geometry';
import type { Face } from '../models/face.model';
import type { FigureContext } from './figure-context';
import { filled, outlined, type Part } from './parts';
import { onBothSides } from './path';

interface Hair {
  /** Hair behind the head. */
  readonly back?: string;
  /** Hair in front of the head. */
  readonly front?: string;
  readonly shine?: string;
  readonly headwearBack?: string;
  readonly headwear?: string;
  readonly headwearFold?: string;
  readonly coversEars?: true;
}

/** An upright strand with round ends. */
const strand = (x: number, y: number, height: number): string =>
  `M${x - 7} ${y}Q${x - 7} ${y - 7} ${x} ${y - 7}Q${x + 7} ${y - 7} ${x + 7} ${y}` +
  `L${x + 7} ${y + height}Q${x + 7} ${y + height + 7} ${x} ${y + height + 7}` +
  `Q${x - 7} ${y + height + 7} ${x - 7} ${y + height}Z`;

const PULLED_BACK =
  'M61 90C57 56 74 37 100 37C126 37 143 56 139 90C134 72 120 60 100 58C80 60 66 72 61 90Z';

const HAIR: Readonly<Record<Face['hair'], Hair>> = {
  Bald: {},
  Short: {
    front:
      'M62 84C59 52 76 36 100 36C124 36 141 52 138 84C134 70 130 62 122 60L78 60C70 62 66 70 62 84Z',
  },
  'Side part': {
    front:
      'M58 88C54 54 70 32 102 32C132 32 146 52 142 88C138 78 136 70 130 64C116 70 92 70 80 60C74 68 64 74 58 88Z',
    shine: 'M80 60C88 50 104 46 118 48',
  },
  Curls: {
    back:
      circle(62, 74, 17) +
      circle(70, 54, 18) +
      circle(88, 42, 18) +
      circle(110, 40, 18) +
      circle(130, 54, 18) +
      circle(139, 74, 17) +
      circle(56, 92, 13) +
      circle(144, 92, 13) +
      circle(100, 50, 18),
    front: circle(74, 60, 13) + circle(92, 53, 13) + circle(111, 53, 13) + circle(127, 61, 12),
  },
  Bob: {
    back: 'M50 90C48 50 70 28 100 28C130 28 152 50 150 90L150 138C142 146 132 146 128 142L72 142C68 146 58 146 50 138Z',
    front:
      'M60 92C58 60 74 40 100 40C126 40 142 60 140 92C138 84 137 80 134 77L66 77C63 80 62 84 60 92Z',
    coversEars: true,
  },
  Bun: {
    back: circle(100, 28, 19),
    front:
      'M58 94C54 58 72 36 100 36C128 36 146 58 142 94C140 80 132 70 122 62C112 72 86 78 70 76C64 80 60 86 58 94Z',
  },
  'Long, straight': {
    back: 'M50 96C46 50 68 28 100 28C132 28 154 50 150 96L156 172C146 182 132 182 126 172L74 172C68 182 54 182 44 172Z',
    front: 'M60 98C56 62 72 36 100 36C128 36 144 62 140 98C136 78 122 66 102 54C84 66 66 76 60 98Z',
    coversEars: true,
  },
  'Long, wavy': {
    back: 'M52 92C46 50 70 26 100 26C130 26 154 50 148 92C160 104 148 116 156 130C164 146 148 156 150 170C138 180 126 172 122 164L78 164C74 172 62 180 50 170C52 156 36 146 44 130C52 116 40 104 52 92Z',
    front:
      'M59 96C54 58 74 33 104 34C130 35 146 60 141 96C138 78 128 66 112 56C100 70 74 72 59 96Z',
    coversEars: true,
  },
  Ponytail: {
    back: 'M128 46C160 38 174 74 162 108C158 124 150 132 142 136C150 112 150 92 134 74Z',
    front: PULLED_BACK,
  },
  Quiff: {
    front:
      'M62 84C58 66 60 52 70 44C74 26 98 16 124 22C146 28 150 50 138 84C136 70 134 62 130 58C112 62 88 62 72 58C67 64 65 72 62 84Z',
    shine: 'M84 44C96 34 112 32 124 38',
  },
  Afro: { back: ellipse(100, 72, 60, 54), front: PULLED_BACK, coversEars: true },
  'Brush cut': {
    front:
      'M61 86C58 64 60 46 65 30L135 30C140 46 142 64 139 86C135 70 131 62 124 58L76 58C69 62 65 70 61 86Z',
  },
  Fringe: {
    front:
      'M58 98C52 58 72 32 100 32C130 32 148 58 142 98C139 88 137 82 133 77C126 84 120 84 114 78C108 85 100 85 94 78C86 85 78 85 70 77C64 82 61 88 58 98Z',
    coversEars: true,
  },
  'Two braids': {
    back:
      ellipse(46, 122, 14, 27) + ellipse(154, 122, 14, 27) + circle(54, 92, 8) + circle(146, 92, 8),
    front: PULLED_BACK,
  },
  Beanie: {
    front:
      'M60 98C58 88 60 82 62 80L68 80C67 88 65 94 60 98ZM140 98C142 88 140 82 138 80L132 80C133 88 135 94 140 98Z',
    headwear: 'M56 80C50 42 74 24 100 24C126 24 150 42 144 80C130 70 70 70 56 80Z',
    headwearFold: 'M53 74C70 62 130 62 147 74L147 89C130 78 70 78 53 89Z',
  },
  Headscarf: {
    headwearBack:
      'M46 100C42 50 66 26 100 26C134 26 158 50 154 100C156 140 146 166 126 180L74 180C54 166 44 140 46 100Z',
    headwear:
      'M58 104C52 62 72 36 100 36C128 36 148 62 142 104C140 78 124 60 100 60C76 60 60 78 58 104Z',
    headwearFold:
      'M60 110C64 140 82 154 100 154C118 154 136 140 140 110C148 146 136 182 100 188C64 182 52 146 60 110Z',
    coversEars: true,
  },
  Twists: {
    back:
      strand(54, 76, 54) +
      strand(64, 58, 86) +
      strand(136, 58, 86) +
      strand(146, 76, 54) +
      ellipse(100, 58, 44, 30),
    front:
      strand(72, 60, 18) +
      strand(84, 50, 16) +
      strand(96, 46, 14) +
      strand(108, 46, 14) +
      strand(120, 50, 16) +
      strand(130, 60, 18),
    coversEars: true,
  },
  'Hair at the sides': {
    back: onBothSides(ellipse(60, 84, 10, 20)),
    front: onBothSides('M62 96C56 84 57 72 64 62C67 72 66 84 65 94Z'),
  },
};

export const coversEars = ({ hair }: Face): boolean => !!HAIR[hair].coversEars;

export function hairBehindHead({ face, fit }: FigureContext): Part[] {
  const { back, headwearBack } = HAIR[face.hair];
  return [
    ...(back ? [filled('hair', 'hair', fit(back))] : []),
    ...(headwearBack ? [filled('hair', 'headwear', fit(headwearBack))] : []),
  ];
}

export function hairInFront({ face, fit, detailed }: FigureContext): Part[] {
  const { front, shine, headwear, headwearFold } = HAIR[face.hair];
  return [
    ...(front ? [filled('hair', 'hair', fit(front))] : []),
    ...(shine && detailed ? [outlined('hair', 'hairShine', fit(shine), 3, 0.7)] : []),
    ...(headwear ? [filled('hair', 'headwear', fit(headwear))] : []),
    ...(headwearFold ? [filled('hair', 'headwearDark', fit(headwearFold))] : []),
  ];
}
