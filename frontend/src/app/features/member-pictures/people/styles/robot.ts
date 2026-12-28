import { circle, polygon } from '../../drawing/geometry';
import { fill, line } from '../../drawing/shapes';
import type { PictureShape } from '../../models/member-picture.model';
import { backgroundShapes } from '../drawing/background';
import { darker, lighter, mix } from '../drawing/oklab';
import { block, onBothSides } from '../drawing/path';
import type { RoleColours } from '../drawing/role-colours';
import { FACE_FEATURES } from '../face/options';
import type { Face } from '../models/face.model';
import type { DrawFace, DrawingStyle, PeopleStyle } from '../models/people-style.model';

/** The measures and colours of one robot. */
interface Robot {
  readonly face: Face;
  readonly colours: RoleColours;
  readonly width: number;
  readonly left: number;
  readonly right: number;
  readonly top: number;
  readonly bottom: number;
  readonly metal: string;
  readonly darkMetal: string;
  readonly glass: string;
  readonly light: string;
  readonly lineWidth: number;
}

const METAL_TINTS = ['#ffffff', '#e8ebf2', '#cfd5e2', '#f4efe4', '#aab2c5'];
const EYE_LINE = 92;

const draw: DrawFace = (face, style, colours) => {
  const robot = robotOf(face, style, colours);
  return [
    ...backgroundShapes(style.background, colours),
    ...body(robot, style),
    ...front(robot),
    ...antenna(robot),
    ...head(robot, style),
    ...visor(robot),
    ...eyes(robot),
    ...brows(robot),
    ...mouth(robot),
  ];
};

function robotOf(face: Face, style: PeopleStyle, colours: RoleColours): Robot {
  const width = 36 + face.width * 12;
  const top = 52 - face.length * 6;
  const tint = METAL_TINTS[FACE_FEATURES.skin.indexOf(face.skin) % METAL_TINTS.length];
  const metal = mix(colours.cloth, tint, 0.62);
  return {
    face,
    colours,
    width,
    left: 100 - width,
    right: 100 + width,
    top,
    bottom: top + 84 + face.length * 14,
    metal,
    darkMetal: darker(metal, 0.2),
    glass: darker(colours.ink, 0.1),
    light: lighter(colours.accent, 0.35),
    lineWidth: 2.4 + style.line / 28,
  };
}

const body = ({ colours, metal, bottom }: Robot, style: PeopleStyle): PictureShape[] => [
  fill(block(34, 162, 132, 60, 14 + style.roundness / 6), colours.cloth),
  fill(block(84, bottom - 6, 32, 34, 4), colours.clothDark),
  line(`M84 ${bottom + 6}L116 ${bottom + 6}`, metal, 2),
  line(`M84 ${bottom + 14}L116 ${bottom + 14}`, metal, 2),
];

function front({ face, colours, light }: Robot): PictureShape[] {
  switch (face.clothes) {
    case 'Suit':
    case 'Tie':
      return [
        fill(block(72, 174, 56, 20, 5), colours.light),
        fill(block(78, 180, 30, 8, 2), colours.accent),
      ];
    case 'Hoodie':
    case 'Dungarees':
      return [fill(circle(100, 184, 10), light)];
    case 'Work jacket':
    case 'Blazer':
      return [
        fill(circle(82, 184, 6), colours.accent),
        fill(circle(100, 184, 6), colours.gold),
        fill(circle(118, 184, 6), colours.light),
      ];
    case 'Turtleneck':
      return [line('M70 176L130 176M70 184L130 184M70 192L110 192', colours.light, 3)];
    case 'V-neck':
      return [
        fill(
          polygon([
            [86, 172],
            [114, 172],
            [100, 194],
          ]),
          colours.light,
        ),
      ];
  }
}

function antenna(robot: Robot): PictureShape[] {
  const { face, colours, left, right, top, darkMetal, light } = robot;
  const single = (colour: string) => [
    line(`M100 ${top + 4}L100 ${top - 20}`, darkMetal, 4),
    fill(circle(100, top - 24, 7), colour),
  ];
  switch (face.hair) {
    case 'Bald':
    case 'Quiff':
      return [];
    case 'Short':
    case 'Afro':
      return single(colours.accent);
    case 'Side part':
    case 'Brush cut':
      return single(light);
    case 'Curls':
    case 'Fringe':
      return [
        line(
          `M${left + 16} ${top + 4}L${left + 4} ${top - 20}M${right - 16} ${top + 4}L${right - 4} ${top - 20}`,
          darkMetal,
          3.6,
        ),
        fill(onBothSides(circle(left + 4, top - 22, 5.5)), colours.accent),
      ];
    case 'Bob':
    case 'Two braids':
      return [
        line(`M100 ${top + 2}L100 ${top - 10}`, darkMetal, 5),
        fill(`M74 ${top - 26}C78 ${top - 4} 122 ${top - 4} 126 ${top - 26}Z`, colours.accent),
      ];
    case 'Bun':
    case 'Beanie':
      return [fill(block(74, top - 14, 52, 20, 6), colours.clothDark)];
    case 'Long, straight':
    case 'Headscarf':
      return [
        fill(`M88 ${top + 4}C84 ${top - 28} 116 ${top - 28} 112 ${top + 4}Z`, colours.accent),
      ];
    case 'Long, wavy':
    case 'Twists':
      return [0, 1, 2, 3, 4].map((i) =>
        line(`M${76 + i * 12} ${top + 4}L${68 + i * 16} ${top - 16}`, colours.hair, 5),
      );
    case 'Ponytail':
    case 'Hair at the sides':
      return [
        fill(
          `M${left + 2} ${top + 16}C${left + 2} ${top - 24} ${right - 2} ${top - 24} ${right - 2} ${top + 16}Z`,
          colours.headwear,
        ),
      ];
  }
}

function head(robot: Robot, style: PeopleStyle): PictureShape[] {
  const { face, colours, width, left, top, bottom, metal, darkMetal } = robot;
  const corner = 8 + (1 - face.chin) * 26 * (0.6 + style.roundness / 100);
  const hasEarLights = face.extra === 'Headset' || face.extra === 'Earrings';
  return [
    fill(onBothSides(block(left - 9, 84, 13, 28, 5)), darkMetal),
    ...(hasEarLights ? [fill(onBothSides(circle(left - 6, 98, 5)), colours.accent)] : []),
    fill(block(left, top, 2 * width, bottom - top, corner), metal),
    ...(style.detail > 40
      ? [
          fill(block(left + 8, top + 7, width * 0.8, 7, 3.5), '#ffffff', 0.45),
          fill(block(left, bottom - 16, 2 * width, 16, Math.min(8, corner)), darkMetal, 0.35),
          fill(onBothSides(circle(left + 9, bottom - 24, 2.4)), darkMetal),
        ]
      : []),
  ];
}

function visor({ face, left, width, glass }: Robot): PictureShape[] {
  if (face.glasses === 'None') return [];
  const radius = face.glasses === 'Square' ? 5 : 16;
  return [fill(block(left + 7, EYE_LINE - 17, 2 * width - 14, 34, radius), glass)];
}

const eyeOffset = (face: Face): number => 15 + face.eyeDistance * 6;

function eyes({ face, glass, light }: Robot): PictureShape[] {
  const hasVisor = face.glasses !== 'None';
  const colour = hasVisor ? light : glass;
  const y = EYE_LINE;
  return [100 - eyeOffset(face), 100 + eyeOffset(face)].flatMap((x) => {
    switch (face.eyes) {
      case 'Dots':
        return [fill(circle(x, y, 6), colour)];
      case 'Big':
        return [fill(circle(x, y, 10), colour), fill(circle(x, y, 5), hasVisor ? glass : light)];
      case 'Almond':
        return [fill(block(x - 8, y - 6, 16, 12, 2), colour)];
      case 'Laughing':
        return [line(`M${x - 8} ${y + 4}Q${x} ${y - 9} ${x + 8} ${y + 4}`, colour, 4.4)];
      case 'Narrow':
        return [fill(block(x - 9, y - 2.5, 18, 5, 2), colour)];
      case 'Tired':
        return [
          fill(
            `M${x - 9} ${y - 3}L${x + 9} ${y - 3}C${x + 9} ${y + 9} ${x - 9} ${y + 9} ${x - 9} ${y - 3}Z`,
            colour,
          ),
        ];
    }
  });
}

function brows({ face, glass, lineWidth }: Robot): PictureShape[] {
  const slope = (face.sternness - 0.5) * 8;
  if (face.glasses !== 'None' || Math.abs(slope) <= 0.5) return [];
  const e = eyeOffset(face);
  const high = 77 - slope;
  const low = 77 + slope;
  return [
    line(
      `M${92 - e} ${high}L${108 - e} ${low}M${108 + e} ${high}L${92 + e} ${low}`,
      glass,
      lineWidth,
    ),
  ];
}

function mouth({ face, bottom, glass, light, lineWidth }: Robot): PictureShape[] {
  const y = bottom - 21;
  const lips = (path: string) => [line(path, glass, lineWidth + 1)];
  switch (face.mouth) {
    case 'Smile':
    case 'Smirk':
      return lips(`M84 ${y - 3}Q100 ${y + 9} 116 ${y - 3}`);
    case 'Laugh':
      return [
        fill(block(80, y - 7, 40, 15, 7), glass),
        line([90, 100, 110].map((x) => `M${x} ${y - 5}L${x} ${y + 6}`).join(''), light, 3),
      ];
    case 'Crooked':
      return lips(`M84 ${y + 3}L98 ${y + 3}L116 ${y - 5}`);
    case 'Straight':
      return [fill(block(82, y - 2.5, 36, 5, 2), glass)];
    case 'Open':
      return [fill(circle(100, y, 7), glass)];
    case 'Strict':
      return lips(`M84 ${y + 4}Q100 ${y - 7} 116 ${y + 4}`);
  }
}

export const ROBOT: DrawingStyle = {
  name: 'Robot',
  description: 'No people: devices with attitude.',
  draw,
  canBeHandDrawn: true,
};
