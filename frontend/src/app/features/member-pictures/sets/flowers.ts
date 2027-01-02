import { ellipse, circle, polygon, box, petal, ring, round } from '../drawing/geometry';
import { fill, line, LEAF_GREEN, DARK_LEAF_GREEN } from '../drawing/shapes';
import type { MemberPicture, PictureShape } from '../models/member-picture.model';

/** A stalk with two leaves, starting at the given height. */
const stem = (y = 100): PictureShape[] => [
  line(`M100 ${y}C100 150 98 170 100 206`, LEAF_GREEN, 8),
  fill(petal(100, 178, 2, 52, 13, -28), LEAF_GREEN),
  fill(petal(100, 186, 2, 50, 13, 208), DARK_LEAF_GREEN),
];

/** Twelve flowers and plants. */
export const FLOWERS: readonly MemberPicture[] = [
  {
    name: 'Sunflower',
    shapes: () => [
      ...stem(),
      fill(
        ring(14, (w) => petal(100, 82, 18, 60, 11, w), 12),
        '#e08a00',
      ),
      fill(
        ring(14, (w) => petal(100, 82, 18, 56, 11, w)),
        '#ffbf2e',
      ),
      fill(circle(100, 82, 25), '#5b3418'),
      fill(
        ring(8, (w) => circle(100 + 14 * Math.cos(w / 57.3), 82 + 14 * Math.sin(w / 57.3), 2.6)) +
          circle(100, 82, 2.6),
        '#8c5a30',
      ),
    ],
  },
  {
    name: 'Tulip',
    shapes: (colour) => [
      ...stem(),
      fill(
        'M58 48C54 100 72 126 100 126S146 100 142 48C130 58 120 66 116 76L100 40L84 76C80 66 70 58 58 48Z',
        colour.main,
      ),
      fill('M100 36C82 60 78 96 100 126C122 96 118 60 100 36Z', colour.dark, 0.35),
      fill('M58 48C54 100 72 126 100 126C82 112 70 84 58 48Z', '#ffffff', 0.22),
    ],
  },
  {
    name: 'Daisy',
    shapes: (colour) => [
      ...stem(),
      fill(
        ring(12, (w) => petal(100, 82, 14, 58, 11, w, 0)),
        '#ffffff',
      ),
      fill(
        ring(12, (w) => petal(100, 82, 14, 30, 4, w)),
        colour.main,
        0.25,
      ),
      fill(circle(100, 82, 19), '#ffc233'),
      fill(circle(95, 77, 6), '#ffffff', 0.4),
    ],
  },
  {
    name: 'Poppy',
    shapes: (colour) => [
      ...stem(),
      fill(ellipse(72, 78, 34, 30, -20) + ellipse(128, 78, 34, 30, 20), colour.dark),
      fill(ellipse(100, 58, 38, 30), colour.main),
      fill(ellipse(100, 102, 40, 28), colour.main),
      fill(ellipse(100, 108, 34, 16), '#ffffff', 0.15),
      fill(circle(100, 82, 14), '#2a1a22'),
      fill(
        ring(8, (w) => circle(100 + 21 * Math.cos(w / 57.3), 82 + 21 * Math.sin(w / 57.3), 2.6)),
        '#2a1a22',
      ),
    ],
  },
  {
    name: 'Cactus',
    shapes: (colour) => [
      fill(box(76, 44, 48, 116, 24), LEAF_GREEN),
      fill('M76 118H62Q46 118 46 102V88Q46 79 54 79T62 88V100H76Z', LEAF_GREEN),
      fill('M124 104H136V82Q136 73 144 73T152 82V104Q152 122 134 122H124Z', DARK_LEAF_GREEN),
      line('M90 60V146M100 54V146M110 60V146', '#ffffff', 2.4, 0.45),
      fill(
        ring(6, (w) => petal(100, 42, 2, 20, 6, w, 0), 30),
        colour.name === 'Green' ? '#c22f57' : colour.accent,
      ),
      fill(circle(100, 42, 5), '#fff2c4'),
      fill(
        polygon([
          [62, 150],
          [138, 150],
          [130, 206],
          [70, 206],
        ]),
        colour.main,
      ),
      fill(box(56, 144, 88, 15, 4), colour.dark),
    ],
  },
  {
    name: 'Lavender',
    shapes: () => [
      line('M100 206V70M100 206C96 160 80 130 66 96M100 206C104 160 120 130 134 96', LEAF_GREEN, 5),
      ...[
        [100, 34, 0],
        [62, 62, -18],
        [138, 62, 18],
      ].flatMap(([x, y, w]) =>
        [0, 1, 2, 3, 4].map((i) => {
          const t = w / 57.3,
            r = i * 14,
            X = x - Math.sin(t) * r,
            Y = y + r;
          return fill(
            ellipse(X - 7, Y, 9, 7, -30 + w) + ellipse(X + 7, Y, 9, 7, 30 + w),
            i % 2 ? '#8b72d6' : '#6a4fb0',
          );
        }),
      ),
    ],
  },
  {
    name: 'Rose',
    shapes: (colour) => [
      ...stem(),
      fill(
        ring(6, (w) => circle(100 + 26 * Math.cos(w / 57.3), 82 + 26 * Math.sin(w / 57.3), 25)),
        colour.dark,
      ),
      fill(
        ring(5, (w) => circle(100 + 17 * Math.cos(w / 57.3), 82 + 17 * Math.sin(w / 57.3), 22), 20),
        colour.main,
      ),
      fill(circle(100, 82, 24), colour.main),
      line(
        'M100 82C104 76 112 82 108 90C102 100 86 94 86 80C88 62 114 60 120 78C124 100 98 112 80 100',
        '#ffffff',
        4,
        0.55,
      ),
    ],
  },
  {
    name: 'Clover',
    shapes: () => [
      line('M100 92C102 140 96 170 108 206', DARK_LEAF_GREEN, 7),
      ...[45, 135, 225, 315].flatMap((w, i) => {
        const t = w / 57.3,
          x = 100 + 32 * Math.cos(t),
          y = 82 + 32 * Math.sin(t),
          q = t + Math.PI / 2;
        return [
          fill(
            circle(
              x + 13 * Math.cos(q) + 7 * Math.cos(t),
              y + 13 * Math.sin(q) + 7 * Math.sin(t),
              18,
            ) +
              circle(
                x - 13 * Math.cos(q) + 7 * Math.cos(t),
                y - 13 * Math.sin(q) + 7 * Math.sin(t),
                18,
              ) +
              polygon([
                [100, 82],
                [x + 27 * Math.cos(q), y + 27 * Math.sin(q)],
                [x - 27 * Math.cos(q), y - 27 * Math.sin(q)],
              ]),
            i % 2 ? '#35985f' : '#45b074',
          ),
          line(
            `M${round(100 + 10 * Math.cos(t))} ${round(82 + 10 * Math.sin(t))}L${round(x + 6 * Math.cos(t))} ${round(y + 6 * Math.sin(t))}`,
            '#ffffff',
            3,
            0.5,
          ),
        ];
      }),
    ],
  },
  {
    name: 'Bellflower',
    shapes: (colour) => [
      line(
        'M64 206C70 120 84 60 118 44C136 38 150 48 152 66M84 100C70 92 58 96 54 108M100 64C110 74 114 84 112 98',
        LEAF_GREEN,
        6,
      ),
      ...[
        [152, 64, 1],
        [54, 106, 0.95],
        [112, 98, 1.05],
      ].map(([x, y, s]) =>
        fill(
          `M${x} ${y - 4}C${x - 16 * s} ${y} ${x - 14 * s} ${y + 24 * s} ${x - 24 * s} ${y + 42 * s}L${x - 12 * s} ${y + 36 * s}L${x} ${y + 48 * s}L${x + 12 * s} ${y + 36 * s}L${x + 24 * s} ${y + 42 * s}C${x + 14 * s} ${y + 24 * s} ${x + 16 * s} ${y} ${x} ${y - 4}Z`,
          colour.main,
        ),
      ),
      fill(circle(152, 114, 4) + circle(54, 154, 4) + circle(112, 150, 4), colour.accent),
    ],
  },
  {
    name: 'Thistle',
    shapes: () => [
      ...stem(120),
      fill(
        ring(9, (_, i) => petal(100, 98, 6, 66, 6, -90 + (i - 4) * 15)),
        '#a04fc0',
      ),
      fill(
        [-4, -3, -2, -1, 0, 1, 2, 3, 4]
          .map((i) => petal(100, 100, 6, 68, 7, -90 + i * 14))
          .join(''),
        '#a855c8',
      ),
      fill([-3, -1, 1, 3].map((i) => petal(100, 100, 6, 60, 5, -90 + i * 13)).join(''), '#d08be6'),
      fill(ellipse(100, 114, 30, 27), LEAF_GREEN),
      line(
        'M76 104L88 116L100 104L112 116L124 104M78 122L89 133L100 122L111 133L122 122',
        '#ffffff',
        3,
        0.45,
      ),
    ],
  },
  {
    name: 'Lotus',
    shapes: (colour) => [
      fill(ellipse(100, 164, 86, 20), colour.main, 0.35),
      fill(ellipse(100, 158, 62, 13), LEAF_GREEN),
      fill(
        [-62, -36, 36, 62].map((w) => petal(100, 148, 4, 84, 18, -90 + w)).join(''),
        colour.dark,
      ),
      fill(
        [-44, -20, 20, 44].map((w) => petal(100, 148, 4, 88, 19, -90 + w)).join(''),
        colour.main,
      ),
      fill(
        [-26, 0, 26].map((w) => petal(100, 148, 4, 82, 16, -90 + w)).join(''),
        colour.light,
        0.75,
      ),
      fill(ellipse(100, 146, 15, 9), '#ffc233'),
    ],
  },
  {
    name: 'Dandelion',
    shapes: (colour) => [
      line('M100 88C100 140 96 170 100 206', LEAF_GREEN, 6),
      fill(circle(100, 82, 54), '#ffffff', 0.45),
      line(
        ring(
          18,
          (w) =>
            `M100 82L${round(100 + 48 * Math.cos(w / 57.3))} ${round(82 + 48 * Math.sin(w / 57.3))}`,
        ) +
          ring(
            9,
            (w) =>
              `M100 82L${round(100 + 30 * Math.cos(w / 57.3))} ${round(82 + 30 * Math.sin(w / 57.3))}`,
            12,
          ),
        colour.main,
        2,
      ),
      fill(
        ring(18, (w) => circle(100 + 50 * Math.cos(w / 57.3), 82 + 50 * Math.sin(w / 57.3), 5)) +
          ring(
            9,
            (w) => circle(100 + 32 * Math.cos(w / 57.3), 82 + 32 * Math.sin(w / 57.3), 4),
            12,
          ),
        '#ffffff',
      ),
      fill(circle(100, 82, 9), colour.dark),
      fill(petal(100, 186, 2, 50, 11, -30) + petal(100, 190, 2, 50, 11, 210), DARK_LEAF_GREEN),
    ],
  },
];
