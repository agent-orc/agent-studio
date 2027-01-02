import { ellipse, circle, polygon, box, petal, ring } from '../drawing/geometry';
import { fill, line, LEAF_GREEN } from '../drawing/shapes';
import type { MemberPicture } from '../models/member-picture.model';

/** Twelve toys. */
export const TOYS: readonly MemberPicture[] = [
  {
    name: 'Rocket',
    shapes: (colour) => [
      fill(
        'M72 118C52 128 46 150 50 166L78 152ZM128 118C148 128 154 150 150 166L122 152Z',
        colour.dark,
      ),
      fill('M84 158L100 196L116 158Z', colour.accent),
      fill('M92 158L100 180L108 158Z', '#fff2c4'),
      fill('M100 18C132 46 136 104 122 158H78C64 104 68 46 100 18Z', colour.light),
      fill('M100 18C116 32 125 53 128 74H72C75 53 84 32 100 18Z', colour.main),
      fill(circle(100, 100, 17), colour.dark),
      fill(circle(100, 100, 11), colour.background),
      fill(box(78, 146, 44, 12), colour.main),
    ],
  },
  {
    name: 'Blocks',
    shapes: (colour) => [
      fill(box(28, 108, 68, 68, 8), colour.main),
      fill(box(104, 108, 68, 68, 8), colour.accent),
      fill(box(66, 34, 68, 68, 8), colour.dark),
      fill(
        polygon([
          [62, 122],
          [82, 160],
          [42, 160],
        ]),
        colour.light,
      ),
      fill(circle(138, 142, 19), colour.light),
      line('M100 50V86M82 68H118', colour.light, 10),
    ],
  },
  {
    name: 'Spinning top',
    shapes: (colour) => [
      line('M100 24V60', colour.dark, 10),
      fill(circle(100, 24, 9), colour.accent),
      fill('M34 86C40 62 160 62 166 86C160 126 118 150 100 184C82 150 40 126 34 86Z', colour.main),
      fill(
        'M42 102C70 122 130 122 158 102C150 118 138 129 128 140C112 146 88 146 72 140C62 129 50 118 42 102Z',
        colour.accent,
      ),
      fill(ellipse(100, 80, 58, 12), colour.light, 0.55),
      line('M48 184H82M118 184H152', colour.dark, 5, 0.35),
    ],
  },
  {
    name: 'Train',
    shapes: (colour) => [
      fill(box(92, 52, 72, 86, 8), colour.main),
      fill(box(104, 66, 46, 32, 5), colour.light),
      fill(box(26, 86, 78, 52, 12), colour.dark),
      fill('M40 86L34 54H62L56 86Z', colour.dark),
      fill(box(30, 46, 36, 11, 4), colour.accent),
      fill(box(84, 42, 88, 13, 5), colour.accent),
      fill(box(20, 134, 150, 12, 4), colour.accent),
      fill(circle(50, 156, 19) + circle(98, 156, 19) + circle(146, 156, 19), '#2a2f42'),
      fill(circle(50, 156, 7) + circle(98, 156, 7) + circle(146, 156, 7), colour.light),
      fill(circle(84, 34, 0) + circle(52, 26, 9) + circle(70, 16, 7), '#ffffff', 0.8),
    ],
  },
  {
    name: 'Teddy',
    shapes: (colour) => [
      fill(circle(58, 52, 24) + circle(142, 52, 24), '#9b6236'),
      fill(circle(58, 52, 12) + circle(142, 52, 12), '#e5bb8c'),
      fill(ellipse(100, 186, 56, 46), '#9b6236'),
      fill(circle(100, 90, 56), '#b0733f'),
      fill(ellipse(100, 112, 27, 21), '#efd2aa'),
      fill(circle(78, 84, 6) + circle(122, 84, 6) + ellipse(100, 102, 9, 6), '#2a1a14'),
      line('M100 108V116M88 118Q100 127 112 118', '#2a1a14', 4),
      fill('M100 156L70 142V172ZM100 156L130 142V172Z', colour.main),
      fill(circle(100, 156, 8), colour.dark),
    ],
  },
  {
    name: 'Kite',
    shapes: (colour) => [
      fill(
        polygon([
          [104, 16],
          [160, 76],
          [92, 150],
          [48, 64],
        ]),
        colour.main,
      ),
      fill(
        polygon([
          [104, 16],
          [160, 76],
          [100, 72],
        ]),
        colour.accent,
      ),
      fill(
        polygon([
          [92, 150],
          [48, 64],
          [100, 72],
        ]),
        colour.dark,
      ),
      fill(
        polygon([
          [104, 16],
          [48, 64],
          [100, 72],
        ]),
        colour.light,
        0.75,
      ),
      line('M92 150C70 166 110 176 84 192', colour.dark, 4),
      fill(
        polygon([
          [84, 158],
          [70, 152],
          [72, 168],
        ]) +
          polygon([
            [86, 160],
            [100, 156],
            [96, 172],
          ]),
        colour.accent,
      ),
    ],
  },
  {
    name: 'Ball',
    shapes: (colour) => [
      fill(ellipse(100, 180, 56, 9), colour.dark, 0.2),
      fill(circle(100, 100, 74), colour.light),
      fill('M100 26C64 48 58 150 100 174C44 176 26 134 26 100S52 28 100 26Z', colour.main),
      fill('M100 26C136 48 142 150 100 174C156 176 174 134 174 100S148 28 100 26Z', colour.accent),
      fill(circle(100, 36, 13), colour.dark),
      fill(ellipse(66, 66, 13, 20, 40), '#ffffff', 0.4),
    ],
  },
  {
    name: 'Abacus',
    shapes: (colour) => [
      fill(box(26, 32, 148, 138, 12), colour.dark),
      fill(box(40, 46, 120, 110, 5), colour.light),
      line('M40 72H160M40 101H160M40 130H160', '#9aa1b5', 4),
      fill(
        circle(56, 72, 11) + circle(80, 72, 11) + circle(104, 72, 11) + circle(144, 101, 11),
        colour.main,
      ),
      fill(
        circle(56, 101, 11) + circle(80, 101, 11) + circle(120, 130, 11) + circle(144, 130, 11),
        colour.accent,
      ),
      fill(circle(144, 72, 11) + circle(56, 130, 11), LEAF_GREEN),
    ],
  },
  {
    name: 'Duck',
    shapes: (colour) => [
      fill(
        'M36 108C48 124 66 116 82 112H150C164 108 170 98 176 92C182 140 154 168 106 168C60 168 38 142 36 108Z',
        '#ffc62e',
      ),
      fill(circle(74, 74, 36), '#ffc62e'),
      fill('M42 72C28 68 18 74 16 82C24 92 38 92 46 86Z', '#f0762a'),
      fill(circle(66, 66, 5.5), '#2a1a14'),
      fill('M92 128C112 116 140 118 150 124C140 148 104 150 92 128Z', '#e8a30c'),
      line(
        'M20 178C36 168 48 188 64 178S92 168 108 178S136 188 152 178S172 170 182 178',
        colour.main,
        7,
      ),
    ],
  },
  {
    name: 'Sailboat',
    shapes: (colour) => [
      line('M98 26V134', colour.dark, 6),
      fill('M106 30C142 62 156 98 158 126H106Z', colour.main),
      fill('M90 46C64 74 50 100 46 126H90Z', colour.accent),
      fill('M28 136H172C166 160 150 174 132 174H68C50 174 34 160 28 136Z', colour.dark),
      fill(box(28, 136, 144, 10), colour.light, 0.8),
      line(
        'M14 184C30 174 42 194 58 184S86 174 102 184S130 194 146 184S172 174 188 184',
        colour.main,
        6,
      ),
      fill(
        polygon([
          [98, 14],
          [98, 32],
          [74, 23],
        ]),
        colour.main,
      ),
    ],
  },
  {
    name: 'Puzzle',
    shapes: (colour) => [
      fill(
        'M36 64H78C70 44 84 32 98 32S126 44 118 64H160V104C180 96 192 110 192 124S180 152 160 144V184H36V144C56 152 66 138 66 124S56 96 36 104Z',
        colour.main,
      ),
      line('M58 82H84M58 162H140', '#ffffff', 7, 0.4),
    ],
  },
  {
    name: 'Yo-yo',
    shapes: (colour) => [
      line('M112 14C142 30 128 52 104 58', colour.dark, 4),
      fill(circle(118, 114, 62), colour.dark),
      fill(circle(98, 114, 66), colour.main),
      fill(circle(98, 114, 44), colour.light),
      fill(
        ring(5, (w) => petal(98, 114, 8, 40, 11, w, 0), -90),
        colour.accent,
      ),
      fill(circle(98, 114, 10), colour.dark),
    ],
  },
];
