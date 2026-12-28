import { ellipse, circle, mirrored, petal, ring } from '../drawing/geometry';
import { eye, fill, line } from '../drawing/shapes';
import type { MemberPicture } from '../models/member-picture.model';

/** The directions of the tail feathers of the peacock; 0 points up. */
const TAIL_ANGLES = [-84, -63, -42, -21, 0, 21, 42, 63, 84];

/** A spot at the tip of every tail feather. */
const tailSpots = (radius: number): string =>
  TAIL_ANGLES.map((w) =>
    circle(100 + 104 * Math.sin(w / 57.3), 140 - 104 * Math.cos(w / 57.3), radius),
  ).join('');

/** Twelve birds in natural colours. The chosen colour shows in the background and in some details. */
export const BIRDS: readonly MemberPicture[] = [
  {
    name: 'Pelican',
    shapes: () => [
      fill(ellipse(136, 184, 74, 46), '#ffffff'),
      line('M126 60C160 92 112 122 128 168', '#ffffff', 36),
      fill('M104 192C116 156 164 146 206 160V206H112Z', '#dbe2ee'),
      fill('M150 206C156 182 180 172 206 174V206Z', '#3a4157'),
      fill('M120 26C140 14 160 22 166 36C152 34 140 38 134 48Z', '#ffffff'),
      fill(circle(122, 58, 30), '#ffffff'),
      fill('M112 62L16 96C22 146 92 152 122 84Z', '#ff9a3d'),
      fill('M112 62L16 96C20 124 46 136 70 132C54 120 60 96 118 80Z', '#ffb763'),
      fill('M112 38C82 50 44 72 14 88C8 92 10 100 18 100L122 80Z', '#ffcf3f'),
      fill('M14 88C8 92 10 100 18 100L34 95L30 80Z', '#e4572e'),
      fill(ellipse(124, 54, 13, 11), '#ffe3a1'),
      ...eye(125, 53, 6.5),
    ],
  },
  {
    name: 'Toucan',
    shapes: () => [
      fill('M106 30C152 30 172 82 164 206H76C70 160 66 132 70 92C72 54 84 30 106 30Z', '#262a3d'),
      fill('M78 74C104 70 120 88 116 118C112 142 88 146 76 134C70 116 70 92 78 74Z', '#fff4d6'),
      fill(
        'M76 134C88 146 112 142 116 118C120 140 108 156 92 156C84 156 78 148 76 134Z',
        '#e4483b',
      ),
      fill('M92 46C50 26 12 50 10 98C10 108 18 110 24 102C38 86 66 90 90 90Z', '#ff9a2e'),
      fill('M92 46C50 26 12 50 10 98C28 70 58 62 92 66Z', '#ffc84a'),
      fill(
        'M22 64C14 74 10 86 10 98C10 108 18 110 24 102C28 97 33 94 38 92C34 80 30 70 22 64Z',
        '#1f2230',
      ),
      fill(circle(108, 66, 15), '#4aa8e8'),
      ...eye(108, 66, 8),
      fill('M130 120C158 124 166 160 160 200C136 186 124 152 130 120Z', '#3b415c'),
    ],
  },
  {
    name: 'Flamingo',
    shapes: (colour) => [
      line('M116 134V204M130 134L150 164L122 176', '#e0567c', 6),
      fill(ellipse(126, 116, 48, 32, -8), '#ff8fae'),
      line('M88 122C40 104 108 74 74 42', '#ff8fae', 17),
      fill(
        'M108 98C136 88 176 96 190 118C160 118 150 138 122 136C100 132 96 108 108 98Z',
        '#ee6b91',
      ),
      fill(circle(74, 42, 17), '#ff8fae'),
      fill('M62 32C42 34 34 52 42 70C50 66 60 58 70 56Z', '#fff1e2'),
      fill('M39 52C36 58 38 64 42 70C48 67 53 63 57 60Z', '#1f2230'),
      ...eye(74, 39, 4.5),
      line('M44 204H172', colour.main, 6, 0.5),
    ],
  },
  {
    name: 'Owl',
    shapes: (colour) => [
      fill(
        'M42 40L78 52H122L158 40C164 70 166 96 164 128C162 176 136 194 100 194S38 176 36 128C34 96 36 70 42 40Z',
        '#8a5a3a',
      ),
      fill(ellipse(100, 148, 42, 42), '#f1d9b0'),
      line('M80 138L88 146L96 138M104 138L112 146L120 138M92 156L100 164L108 156', '#b98251', 5),
      fill(mirrored(circle(72, 90, 31)), '#fbeccd'),
      fill(mirrored(circle(74, 90, 19)), colour.accent),
      fill(mirrored(circle(74, 90, 12)), '#1f2230'),
      fill(circle(78, 86, 4) + circle(130, 86, 4), '#ffffff'),
      fill('M100 94L112 108L100 126L88 108Z', '#ff9a2e'),
      fill(mirrored('M38 116C28 146 36 176 60 186C58 158 52 134 38 116Z'), '#6d432a'),
    ],
  },
  {
    name: 'Penguin',
    shapes: (colour) => [
      fill(ellipse(74, 188, 22, 9) + ellipse(126, 188, 22, 9), '#ff9a2e'),
      fill(mirrored('M48 96C26 116 22 144 30 160C46 152 54 134 56 116Z'), '#1f2540'),
      fill(
        'M100 18C142 18 156 52 156 104C156 156 136 188 100 188S44 156 44 104C44 52 58 18 100 18Z',
        '#2b3252',
      ),
      fill(
        'M100 60C108 44 140 44 138 76C138 88 134 94 136 112C142 158 122 180 100 180S58 158 64 112C66 94 62 88 62 76C60 44 92 44 100 60Z',
        '#ffffff',
      ),
      ...eye(82, 70),
      ...eye(118, 70),
      fill('M86 82H114L100 98Z', '#ff9a2e'),
      fill('M58 104C84 118 116 118 142 104L144 118C116 132 84 132 56 118Z', colour.main),
      fill('M114 122L130 118L136 152L120 154Z', colour.dark),
    ],
  },
  {
    name: 'Parrot',
    shapes: () => [
      fill('M108 26C150 28 166 74 160 206H72C68 172 62 146 62 104C62 58 76 26 108 26Z', '#e23d3d'),
      fill('M118 116C150 116 168 152 162 206H124C112 176 108 140 118 116Z', '#2a78d6'),
      fill(
        'M118 116C140 116 156 134 160 160C140 164 122 150 114 134C114 126 116 120 118 116Z',
        '#ffc62e',
      ),
      fill('M70 62C84 48 112 52 118 74C122 96 100 110 78 104C70 92 66 76 70 62Z', '#ffffff'),
      fill('M74 54C42 50 26 74 34 112C40 120 46 116 48 108C54 98 68 100 78 98Z', '#3a3042'),
      fill('M74 54C42 50 26 74 34 112C40 82 54 72 80 72Z', '#f5e6c8'),
      ...eye(92, 74, 7),
      line('M112 28C118 12 132 10 140 14M120 32C130 22 142 22 150 28', '#e23d3d', 9),
    ],
  },
  {
    name: 'Hummingbird',
    shapes: (colour) => [
      fill('M108 96C96 58 112 24 148 14C160 46 148 82 122 104Z', '#9fd8cf', 0.95),
      fill('M114 98C122 64 146 40 182 40C182 72 158 100 126 110Z', '#5fb9ae', 0.9),
      fill(
        'M66 66C92 62 118 82 128 108C140 134 152 152 176 176C152 180 134 174 122 160C92 154 70 132 62 104Z',
        '#17877c',
      ),
      fill('M54 82C52 106 66 138 106 148C92 128 84 108 80 84Z', '#ffffff'),
      fill('M54 84C54 98 60 110 68 118C80 112 86 98 84 86Z', '#e23d6d'),
      fill(circle(68, 74, 21), '#17877c'),
      line('M50 74L6 62', '#2a2f42', 5),
      ...eye(64, 70, 5),
      fill(
        ring(5, (w) => circle(22 + 9 * Math.cos(w / 57.3), 130 + 9 * Math.sin(w / 57.3), 8)),
        colour.main,
        0.85,
      ),
      fill(circle(22, 130, 6), colour.accent),
    ],
  },
  {
    name: 'Puffin',
    shapes: () => [
      fill('M112 24C158 26 174 84 166 206H66C64 160 62 132 66 92C68 50 84 24 112 24Z', '#242a40'),
      fill('M78 128C100 118 126 132 132 160V206H66C64 172 66 146 78 128Z', '#ffffff'),
      fill(ellipse(102, 76, 34, 31), '#ffffff'),
      fill('M80 46C48 40 22 62 14 96C40 108 66 106 84 104C92 86 90 62 80 46Z', '#ff7a2e'),
      fill(
        'M80 46C74 46 68 46 62 47C70 66 70 86 64 107C72 107 78 105 84 104C92 86 90 62 80 46Z',
        '#3c5a8c',
      ),
      line('M52 52C58 68 58 88 52 106', '#ffd25a', 6),
      ...eye(110, 70, 6.5),
      line('M100 58L120 56', '#242a40', 5),
    ],
  },
  {
    name: 'Rooster',
    shapes: () => [
      fill('M84 38C74 20 92 8 100 24C106 6 126 10 124 28C140 18 152 34 138 50Z', '#e23d3d'),
      fill(
        'M112 34C146 36 152 70 154 104C160 146 176 160 182 206H58C62 170 78 146 80 112C76 100 74 86 76 70C78 48 92 34 112 34Z',
        '#fff6e8',
      ),
      fill(
        'M80 112C78 146 62 170 58 206H182C176 160 160 146 154 104C146 120 138 122 130 116C124 130 112 130 106 118C98 126 86 124 80 112Z',
        '#e08a2e',
      ),
      fill(
        'M58 206C62 184 70 170 74 156L88 176L104 158L120 178L138 158L152 176L166 160C174 174 180 188 182 206Z',
        '#a8472a',
      ),
      fill('M80 62L38 78L78 92Z', '#ffb02e'),
      fill('M72 90C58 98 58 124 72 126C84 124 86 102 82 92Z', '#e23d3d'),
      fill(ellipse(98, 74, 16, 13), '#e23d3d'),
      ...eye(98, 70, 5.5),
    ],
  },
  {
    name: 'Peacock',
    shapes: () => [
      fill(TAIL_ANGLES.map((w) => petal(100, 140, 10, 128, 19, -90 + w, 0)).join(''), '#1c8f6e'),
      fill(tailSpots(13), '#ffc62e'),
      fill(tailSpots(7), '#243f9c'),
      line('M100 72V52M92 74L84 56M108 74L116 56', '#243f9c', 4),
      fill(circle(100, 50, 5) + circle(83, 54, 5) + circle(117, 54, 5), '#2f6fe0'),
      fill(
        'M100 66C122 66 126 88 120 106C120 124 138 142 138 172C138 194 120 206 100 206S62 194 62 172C62 142 80 124 80 106C74 88 78 66 100 66Z',
        '#2f6fe0',
      ),
      ...eye(90, 88, 5),
      ...eye(110, 88, 5),
      fill('M92 96H108L100 110Z', '#ffc62e'),
    ],
  },
  {
    name: 'Swan',
    shapes: (colour) => [
      fill(
        'M70 134C104 116 150 116 188 86C194 134 168 170 118 170C80 170 58 156 56 140Z',
        '#ffffff',
      ),
      line('M76 146C34 122 112 82 66 46', '#ffffff', 21),
      fill(
        'M104 142C124 126 158 124 178 108C174 138 150 156 124 156C112 156 106 150 104 142Z',
        '#dbe2ee',
      ),
      fill(circle(66, 46, 18), '#ffffff'),
      fill('M54 40L20 62C22 70 36 70 58 60Z', '#ff8a2e'),
      fill('M60 34C50 38 48 48 52 58L64 54Z', '#1f2230'),
      ...eye(70, 42, 4),
      line(
        'M8 176C22 166 34 186 50 176S78 166 94 176S122 186 138 176S166 166 192 178',
        colour.main,
        7,
      ),
    ],
  },
  {
    name: 'Kiwi',
    shapes: (colour) => [
      line('M92 156L84 190H70M124 156L130 190H116', '#c98a4a', 7),
      fill(ellipse(114, 112, 60, 52), '#8a5f3c'),
      line(
        'M110 78L118 92M134 84L140 100M150 108L152 122M92 100L98 114M118 112L124 128M140 134L140 146M98 134L104 146',
        '#6d472a',
        5,
      ),
      fill(circle(62, 78, 29), '#9c6e48'),
      line('M42 90C28 104 20 124 14 150', '#f0c890', 9),
      ...eye(58, 74, 5.5),
      line('M160 168C172 160 178 176 190 168M12 190H40', colour.main, 5, 0.6),
    ],
  },
];
