import { circle, ellipse, polygon } from '../../drawing/geometry';
import { fill, line } from '../../drawing/shapes';
import type { PictureShape } from '../../models/member-picture.model';
import { backgroundShapes } from '../drawing/background';
import { block, onBothSides } from '../drawing/path';
import type { ColourRole } from '../drawing/role-colours';
import { FACE_FEATURES } from '../face/options';
import type { Face } from '../models/face.model';
import type { DrawFace, DrawingStyle } from '../models/people-style.model';

/** The measures of a head built from simple forms. */
interface Head {
  readonly width: number;
  readonly left: number;
  readonly right: number;
  readonly top: number;
  readonly height: number;
  readonly bottom: number;
  readonly corner: number;
  readonly eyeOffset: number;
  readonly mouthLine: number;
}

interface Pen {
  readonly area: (role: ColourRole, path: string, opacity?: number) => PictureShape;
  readonly stroke: (role: ColourRole, path: string, width: number) => PictureShape;
  readonly width: number;
}

const EYE_LINE = 96;

const draw: DrawFace = (face, style, colours) => {
  const pen: Pen = {
    area: (role, path, opacity) => fill(path, colours[role], opacity),
    stroke: (role, path, width) => line(path, colours[role], width),
    width: 3 + style.line / 20,
  };
  const head = headOf(face);
  return [
    ...backgroundShapes(style.background, colours),
    ...body(face, head, pen),
    ...hairBehind(face, head, pen),
    ...headShapes(head, pen),
    ...hairOnTop(face, head, pen),
    ...eyes(face, head, pen, 7 * (1 + (style.roundness - 30) / 250)),
    ...brows(face, head, pen),
    nose(face, pen),
    ...beard(face, head, pen),
    ...mouth(face, head, pen),
    ...glasses(face, head, pen),
    ...extra(face, head, pen),
  ];
};

function headOf(face: Face): Head {
  const width = 34 + face.width * 10;
  const top = 48 - face.length * 8;
  const height = 96 + face.length * 12;
  const bottom = top + height;
  return {
    width,
    left: 100 - width,
    right: 100 + width,
    top,
    height,
    bottom,
    corner: width * (1 - face.chin * 0.75),
    eyeOffset: 12 + face.eyeDistance * 5,
    mouthLine: bottom - 20,
  };
}

function body(face: Face, { bottom }: Head, { area }: Pen): PictureShape[] {
  const clothes = FACE_FEATURES.clothes.indexOf(face.clothes);
  const shoulders = [
    'M16 200C16 170 40 156 100 156C160 156 184 170 184 200Z',
    polygon([
      [20, 200],
      [46, 158],
      [154, 158],
      [180, 200],
    ]),
    block(28, 160, 144, 40),
    ellipse(100, 214, 82, 58),
  ];
  const collars = [
    polygon([
      [84, 158],
      [116, 158],
      [100, 190],
    ]),
    ellipse(100, 160, 18, 14),
    block(90, 158, 20, 42),
    polygon([
      [100, 160],
      [120, 200],
      [80, 200],
    ]),
  ];
  return [
    area('cloth', shoulders[clothes % 4]),
    area('skinShade', block(86, bottom - 12, 28, 32)),
    area(clothes > 3 ? 'accent' : 'light', collars[Math.floor(clothes / 2)]),
  ];
}

function hairBehind(face: Face, head: Head, { area }: Pen): PictureShape[] {
  const { left, right, top, width } = head;
  const curtain = (role: ColourRole, height: number, radius: number) =>
    area(role, block(left - 12, top - 10, 2 * width + 24, height, radius));
  switch (face.hair) {
    case 'Bob':
      return [curtain('hair', 104, 20)];
    case 'Long, straight':
    case 'Twists':
      return [curtain('hair', 136, 20)];
    case 'Long, wavy':
      return [curtain('hair', 136, 44)];
    case 'Headscarf':
      return [curtain('headwear', 136, 20)];
    case 'Afro':
    case 'Curls':
      return [area('hair', ellipse(100, top + 26, width + 20, 46))];
    case 'Bun':
      return [area('hair', circle(100, top - 10, 17))];
    case 'Two braids':
      return [area('hair', onBothSides(circle(left - 8, 108, 14)))];
    case 'Ponytail':
      return [
        area(
          'hair',
          polygon([
            [right - 12, top + 8],
            [right + 30, top + 20],
            [right + 8, 130],
          ]),
        ),
      ];
    default:
      return [];
  }
}

function headShapes(head: Head, { area }: Pen): PictureShape[] {
  const { left, right, top, bottom, width, height, corner } = head;
  const shade =
    corner > 12
      ? `M100 ${top}L${right - corner} ${top}Q${right} ${top} ${right} ${top + corner}` +
        `L${right} ${bottom - corner}Q${right} ${bottom} ${right - corner} ${bottom}L100 ${bottom}Z`
      : block(100, top, width, height);
  return [
    area('skin', block(left, top, 2 * width, height, corner)),
    area('skinShade', shade, 0.55),
  ];
}

function hairOnTop(face: Face, { left, right, top, width }: Head, { area }: Pen): PictureShape[] {
  const dome = (x0: number, x1: number, y0: number, y1: number) =>
    `M${x0} ${y0}C${x0} ${y1} ${x1} ${y1} ${x1} ${y0}Z`;
  switch (face.hair) {
    case 'Bald':
      return [];
    case 'Hair at the sides':
      return [area('hair', onBothSides(block(left - 5, 72, 10, 30)))];
    case 'Beanie':
      return [
        area('headwear', dome(left - 3, right + 3, top + 30, top - 22)),
        area('headwearDark', block(left - 6, top + 24, 2 * width + 12, 12)),
      ];
    case 'Headscarf':
      return [area('headwear', dome(left - 3, right + 3, top + 30, top - 22))];
    default: {
      const forms = [
        dome(left, right, top + 32, top - 16),
        polygon([
          [left, top + 36],
          [left, top - 4],
          [right, top - 4],
          [right, top + 14],
        ]),
        block(left - 2, top - 8, 2 * width + 4, 28),
        polygon([
          [left - 3, top + 30],
          [100, top - 20],
          [right + 3, top + 30],
        ]),
      ];
      return [area('hair', forms[FACE_FEATURES.hair.indexOf(face.hair) % 4])];
    }
  }
}

function eyes(face: Face, { eyeOffset }: Head, { area }: Pen, radius: number): PictureShape[] {
  const y = EYE_LINE;
  return [100 - eyeOffset, 100 + eyeOffset].flatMap((x) => {
    switch (face.eyes) {
      case 'Dots':
        return [area('ink', circle(x, y, radius - 1))];
      case 'Big':
        return [area('white', circle(x, y, radius + 3)), area('ink', circle(x, y, radius - 2.5))];
      case 'Almond':
        return [
          area(
            'white',
            polygon([
              [x - 10, y],
              [x, y - 8],
              [x + 10, y],
              [x, y + 8],
            ]),
          ),
          area('ink', circle(x, y, 4)),
        ];
      case 'Laughing':
        return [
          area('ink', `M${x - 8} ${y + 3}C${x - 8} ${y - 9} ${x + 8} ${y - 9} ${x + 8} ${y + 3}Z`),
        ];
      case 'Narrow':
        return [area('ink', block(x - 8, y - 2.5, 16, 5))];
      case 'Tired':
        return [
          area(
            'ink',
            `M${x - 8} ${y - 2}L${x + 8} ${y - 2}C${x + 8} ${y + 9} ${x - 8} ${y + 9} ${x - 8} ${y - 2}Z`,
          ),
        ];
    }
  });
}

function brows(face: Face, { eyeOffset: e }: Head, { stroke, width }: Pen): PictureShape[] {
  const slope = (face.sternness - 0.5) * 7;
  const lift = face.mouth === 'Crooked' ? 5 : 0;
  return [
    stroke('brow', `M${92 - e} ${80 - slope}L${108 - e} ${80 + slope}`, width),
    stroke('brow', `M${108 + e} ${80 - slope - lift}L${92 + e} ${80 + slope - lift}`, width),
  ];
}

function nose(face: Face, { area }: Pen): PictureShape {
  const forms: Record<Face['nose'], string> = {
    Hook: polygon([
      [100, 94],
      [110, 114],
      [100, 114],
    ]),
    Line: block(97, 96, 6, 18),
    Button: circle(100, 111, 6),
    Wedge: polygon([
      [100, 96],
      [109, 114],
      [91, 114],
    ]),
    Wide: block(91, 108, 18, 7, 3),
  };
  return area('accent', forms[face.nose]);
}

function beard(face: Face, head: Head, { area }: Pen): PictureShape[] {
  const { left, right, bottom, mouthLine: y } = head;
  const between = (x0: number, x1: number) =>
    `M${x0} ${y - 9}L${x1} ${y - 9}L${x1} ${y}C${x1} ${bottom + 14} ${x0} ${bottom + 14} ${x0} ${y}Z`;
  switch (face.beard) {
    case 'Full beard':
      return [area('hair', between(left, right))];
    case 'Goatee':
      return [area('hair', between(82, 118))];
    case 'Moustache':
      return [area('hair', block(82, y - 11, 36, 6, 3))];
    default:
      return [];
  }
}

function mouth(face: Face, { mouthLine: y }: Head, { area, stroke, width }: Pen): PictureShape[] {
  const lips = (path: string) => stroke(face.beard === 'Full beard' ? 'light' : 'lip', path, width);
  switch (face.mouth) {
    case 'Smile':
      return [lips(`M87 ${y - 2}Q100 ${y + 10} 113 ${y - 2}`)];
    case 'Smirk':
      return [lips(`M87 ${y - 2}Q100 ${y + 10} 113 ${y - 6}`)];
    case 'Laugh':
      return [area('white', `M84 ${y - 5}L116 ${y - 5}C116 ${y + 13} 84 ${y + 13} 84 ${y - 5}Z`)];
    case 'Crooked':
      return [lips(`M87 ${y + 3}L113 ${y - 4}`)];
    case 'Straight':
      return [lips(`M87 ${y}L113 ${y}`)];
    case 'Open':
      return [area('throat', circle(100, y, 7))];
    case 'Strict':
      return [lips(`M88 ${y + 4}Q100 ${y - 6} 112 ${y + 4}`)];
  }
}

function glasses(face: Face, head: Head, { area, stroke }: Pen): PictureShape[] {
  if (face.glasses === 'None') return [];
  const { left, right, eyeOffset: e } = head;
  const y = EYE_LINE;
  const lens = (x: number) =>
    face.glasses === 'Round'
      ? circle(x, y, 13)
      : block(x - 12, y - 10, 24, 20, face.glasses === 'Cat eye' ? 8 : 0);
  const lenses = lens(99 - e) + lens(101 + e);
  return [
    face.glasses === 'Dark' ? area('frame', lenses) : stroke('frame', lenses, 3.4),
    stroke(
      'frame',
      `M${left} ${y - 3}L${88 - e} ${y - 3}M${112 + e} ${y - 3}L${right} ${y - 3}`,
      3,
    ),
  ];
}

function extra(face: Face, { left }: Head, { area }: Pen): PictureShape[] {
  switch (face.extra) {
    case 'Headset':
    case 'Headphones':
      return [area('device', onBothSides(block(left - 10, 84, 13, 28, 4)))];
    case 'Earrings': {
      const earring = polygon([
        [left - 2, 112],
        [left + 4, 124],
        [left - 8, 124],
      ]);
      return [area('gold', onBothSides(earring))];
    }
    case 'Badge':
      return [area('light', block(126, 172, 22, 16))];
    case 'Freckles':
      return [area('freckle', onBothSides(circle(80, 112, 2) + circle(86, 115, 2)))];
    default:
      return [];
  }
}

export const BAUHAUS: DrawingStyle = {
  name: 'Bauhaus',
  description: 'Circle, square and triangle.',
  draw,
  canBeHandDrawn: true,
};
