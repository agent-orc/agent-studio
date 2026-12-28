import { circle } from '../../drawing/geometry';
import type { Face } from '../models/face.model';
import { filled, outlined, type Part } from './parts';
import type { ColourRole } from './role-colours';
import { onBothSides } from './path';

const BODY = 'M20 200C22 172 48 160 82 156L118 156C152 160 178 172 180 200Z';

const piece = (colour: ColourRole, path: string): Part => filled('clothes', colour, path);

const CLOTHES: Readonly<Record<Face['clothes'], readonly Part[]>> = {
  Suit: [
    piece('cloth', BODY),
    piece('light', 'M80 150L120 150L120 168C112 178 88 178 80 168Z'),
    piece('clothDark', onBothSides('M80 157L70 176L94 200L100 200L84 168Z')),
  ],
  Hoodie: [
    piece('cloth', 'M18 200C22 170 50 160 84 154L116 154C150 160 178 170 182 200Z'),
    piece('light', 'M84 152C88 170 112 170 116 152L124 156C120 184 80 184 76 156Z'),
    outlined('clothes', 'light', onBothSides('M88 178L86 196'), 2.6),
  ],
  'Work jacket': [
    piece('cloth', BODY),
    piece('light', 'M88 156L112 156L100 178Z'),
    piece('clothDark', 'M82 152L100 178L118 152L129 160L104 200L96 200L71 160Z'),
  ],
  Turtleneck: [
    piece('cloth', BODY),
    piece('clothDark', 'M80 146L120 146L120 164C110 174 90 174 80 164Z'),
  ],
  'V-neck': [
    piece('cloth', BODY),
    piece('light', 'M84 154L100 172L116 154L122 160L100 186L78 160Z'),
  ],
  Tie: [
    piece('cloth', BODY),
    piece('light', 'M82 154L100 174L118 154L126 158L108 200L92 200L74 158Z'),
    piece('clothDark', 'M95 172L105 172L109 200L91 200Z'),
  ],
  Dungarees: [
    piece('light', BODY),
    piece('cloth', 'M70 176L130 176L130 200L70 200Z'),
    piece('cloth', onBothSides('M60 162L70 159L82 180L70 180Z')),
    piece('accent', onBothSides(circle(76, 180, 3.5))),
  ],
  Blazer: [
    piece('cloth', BODY),
    piece('accent', 'M84 154L116 154L108 200L92 200Z'),
    piece('clothDark', onBothSides('M84 152L72 160L80 172L74 178L95 200L98 200L90 172Z')),
  ],
};

export const clothes = (face: Face): readonly Part[] => CLOTHES[face.clothes];
