import { circle, polygon, box, grid, seededRandom, round } from '../drawing/geometry';
import { fill, line } from '../drawing/shapes';
import type { MemberPicture } from '../models/member-picture.model';

/** Four parallel diagonal bands; `start` is the left edge of the first one at the bottom. */
const stripes = (start: number, width: number): string =>
  [0, 100, 200, 300]
    .map((offset) => start + offset)
    .map((x) =>
      polygon([
        [x, 200],
        [x + width, 200],
        [x + width + 200, 0],
        [x + 200, 0],
      ]),
    )
    .join('');

/** Twelve patterns that fill the whole square. */
export const PATTERNS: readonly MemberPicture[] = [
  {
    name: 'Rings',
    shapes: (colour) => [
      fill(circle(100, 100, 92), colour.main),
      fill(circle(100, 100, 72), colour.light),
      fill(circle(100, 100, 53), colour.accent),
      fill(circle(100, 100, 34), colour.dark),
      fill(circle(100, 100, 15), colour.light),
    ],
  },
  {
    name: 'Zigzag',
    shapes: (colour) =>
      [0, 1, 2, 3, 4].map((i) =>
        line(
          `M-10 ${24 + i * 40}L20 ${-2 + i * 40}L60 ${34 + i * 40}L100 ${-2 + i * 40}L140 ${34 + i * 40}L180 ${-2 + i * 40}L220 ${34 + i * 40}`,
          [colour.main, colour.accent, colour.dark][i % 3],
          15,
        ),
      ),
  },
  {
    name: 'Weave',
    shapes: (colour) => [
      fill(
        grid(4, (x, y, w, i, j) => ((i + j) % 2 ? box(x + 4, y - 3, w - 8, w + 6, 6) : '')),
        colour.main,
      ),
      fill(
        grid(4, (x, y, w, i, j) => ((i + j) % 2 ? '' : box(x - 3, y + 4, w + 6, w - 8, 6))),
        colour.dark,
      ),
      fill(
        grid(4, (x, y, w, i, j) => ((i + j) % 2 ? '' : box(x + 6, y + 20, w - 12, 10, 5))),
        colour.accent,
      ),
    ],
  },
  {
    name: 'Checks',
    shapes: (colour) => [
      fill(
        grid(5, (x, y, w, i, j) => ((i + j) % 2 ? '' : box(x, y, w, w))),
        colour.main,
      ),
      fill(
        grid(5, (x, y, w, i, j) => ((i + j) % 2 ? '' : box(x + 13, y + 13, w - 26, w - 26, 2))),
        colour.light,
      ),
      fill(
        grid(5, (x, y, w, i, j) => ((i + j) % 2 ? box(x + 13, y + 13, w - 26, w - 26, 2) : '')),
        colour.dark,
      ),
    ],
  },
  {
    name: 'Waves',
    shapes: (colour) =>
      [0, 1, 2, 3, 4, 5].map((i) =>
        fill(
          `M0 ${10 + i * 36}C25 ${-14 + i * 36} 25 ${-14 + i * 36} 50 ${10 + i * 36}S75 ${34 + i * 36} 100 ${10 + i * 36}S125 ${-14 + i * 36} 150 ${10 + i * 36}S175 ${34 + i * 36} 200 ${10 + i * 36}V200H0Z`,
          [colour.light, colour.main, colour.background, colour.accent, colour.dark, colour.main][
            i
          ],
        ),
      ),
  },
  {
    name: 'Stripes',
    shapes: (colour) => [
      fill(stripes(-100, 28), colour.main),
      fill(stripes(-58, 14), colour.dark),
      fill(stripes(-30, 14), colour.accent),
    ],
  },
  {
    name: 'Dots',
    shapes: (colour) => [
      fill(
        grid(4, (x, y, w, i, j) => ((i + j) % 2 ? '' : circle(x + 25, y + 25, 19))),
        colour.main,
      ),
      fill(
        grid(4, (x, y, w, i, j) => ((i + j) % 2 ? circle(x + 25, y + 25, 11) : '')),
        colour.dark,
      ),
      fill(
        grid(4, (x, y, w, i, j) => ((i + j) % 2 ? '' : circle(x + 25, y + 25, 7))),
        colour.accent,
      ),
    ],
  },
  {
    name: 'Triangles',
    shapes: (colour) => [
      fill(
        grid(4, (x, y, w) =>
          polygon([
            [x, y + w],
            [x + w / 2, y],
            [x + w, y + w],
          ]),
        ),
        colour.main,
      ),
      fill(
        grid(4, (x, y, w, i, j) =>
          (i + j) % 2
            ? polygon([
                [x, y + w],
                [x + w / 2, y],
                [x + w, y + w],
              ])
            : '',
        ),
        colour.dark,
      ),
      fill(
        grid(4, (x, y, w, i, j) =>
          (i + 2 * j) % 3
            ? ''
            : polygon([
                [x, y],
                [x + w, y],
                [x + w / 2, y + w],
              ]),
        ),
        colour.accent,
      ),
    ],
  },
  {
    name: 'Scales',
    shapes: (colour) =>
      [0, 1, 2, 3, 4].flatMap((row) => {
        const odd = row % 2 === 1;
        const scales = (radius: number) =>
          [-1, 0, 1, 2, 3]
            .map((i) => circle(i * 66 + (odd ? 66 : 33), 206 - (4 - row) * 46, radius))
            .join('');
        return [
          fill(scales(33), odd ? colour.dark : colour.main),
          fill(scales(23), colour.light),
          fill(scales(13), colour.accent),
        ];
      }),
  },
  {
    name: 'Quarters',
    shapes: (colour) => {
      const random = seededRandom(5);
      const tones = [colour.main, colour.dark, colour.accent, colour.light];
      return Array.from({ length: 16 }, (_, cell) => {
        const corner = Math.floor(random() * 4);
        const tone = tones[Math.floor(random() * 4)];
        const right = corner % 2 === 1;
        const bottom = corner > 1;
        const x = ((cell % 4) + (right ? 1 : 0)) * 50;
        const y = (Math.floor(cell / 4) + (bottom ? 1 : 0)) * 50;
        const dx = right ? -50 : 50;
        const dy = bottom ? -50 : 50;
        return fill(
          `M${x} ${y}H${x + dx}C${x + dx} ${round(y + dy * 0.552)} ${round(x + dx * 0.552)} ${y + dy} ${x} ${y + dy}Z`,
          tone,
        );
      });
    },
  },
  {
    name: 'Terrazzo',
    shapes: (colour) => {
      const random = seededRandom(11);
      const tones = [colour.main, colour.dark, colour.accent, colour.light];
      // The order of the random calls decides the drawing.
      return Array.from({ length: 30 }, (_, chip) => {
        const x = (chip % 6) * 36 + 8 + random() * 16;
        const y = Math.floor(chip / 6) * 42 + 10 + random() * 18;
        const size = 9 + random() * 11;
        const turn = random() * 6.3;
        const corners = 3 + Math.floor(random() * 3);
        const points = Array.from({ length: corners }, (_, corner) => {
          const angle = turn + (corner * 6.28) / corners;
          return [
            x + size * (0.7 + random() * 0.5) * Math.cos(angle),
            y + size * (0.7 + random() * 0.5) * Math.sin(angle),
          ] as const;
        });
        return fill(polygon(points), tones[chip % 4]);
      });
    },
  },
  {
    name: 'Plus',
    shapes: (colour) => [
      fill(
        grid(3, (x, y) => box(x + 24, y + 8, 19, 51, 3) + box(x + 8, y + 24, 51, 19, 3)),
        colour.main,
      ),
      fill(
        grid(3, (x, y, w, i, j) =>
          (i + j) % 2 ? box(x + 24, y + 8, 19, 51, 3) + box(x + 8, y + 24, 51, 19, 3) : '',
        ),
        colour.dark,
      ),
      fill(
        grid(3, (x, y) => circle(x + 33.5, y + 33.5, 5)),
        colour.accent,
      ),
    ],
  },
];
