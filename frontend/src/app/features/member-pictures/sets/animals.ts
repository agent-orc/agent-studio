import { ellipse, circle, box, mirrored, petal, ring } from '../drawing/geometry';
import { eye, fill, line, LEAF_GREEN } from '../drawing/shapes';
import type { MemberPicture } from '../models/member-picture.model';

/** Twelve animals in natural colours. The chosen colour shows in the background and in some details. */
export const ANIMALS: readonly MemberPicture[] = [
  {
    name: 'Fox',
    shapes: () => [
      fill(mirrored('M32 26L36 96L88 62Z'), '#e8702a'),
      fill(mirrored('M42 44L46 80L72 62Z'), '#3a2430'),
      fill(
        'M100 48C140 48 168 74 172 104C158 142 126 176 100 182C74 176 42 142 28 104C32 74 60 48 100 48Z',
        '#f0803a',
      ),
      fill(mirrored('M28 104C52 100 78 112 100 160V182C74 176 42 142 28 104Z'), '#fff6ec'),
      ...eye(70, 104, 8),
      ...eye(130, 104, 8),
      fill(ellipse(100, 164, 13, 10), '#2a1a22'),
    ],
  },
  {
    name: 'Panda',
    shapes: () => [
      fill(mirrored(circle(46, 52, 25)), '#262a3a'),
      fill(ellipse(100, 106, 74, 68), '#ffffff'),
      fill(ellipse(66, 100, 19, 24, 28) + ellipse(134, 100, 19, 24, -28), '#262a3a'),
      fill(circle(73, 94, 5.5) + circle(131, 94, 5.5), '#ffffff'),
      fill(ellipse(100, 128, 12, 8), '#262a3a'),
      line('M100 136V144M84 146Q100 160 116 146', '#262a3a', 5),
      line('M124 178C144 168 162 172 180 158', LEAF_GREEN, 8),
      fill(petal(158, 168, 2, 34, 9, -70) + petal(170, 164, 2, 34, 9, 40), LEAF_GREEN),
    ],
  },
  {
    name: 'Elephant',
    shapes: () => [
      fill(mirrored('M66 58C26 34 6 66 12 104C18 142 50 150 70 128Z'), '#8b97b4'),
      fill(mirrored('M60 74C36 58 24 76 28 102C32 124 50 130 62 116Z'), '#f2b8c4'),
      fill(
        'M100 32C140 32 152 66 146 104C142 122 128 130 124 146C122 170 124 190 100 192C76 190 78 170 76 146C72 130 58 122 54 104C48 66 60 32 100 32Z',
        '#a5b0ca',
      ),
      line('M84 146Q100 152 116 146M84 162Q100 168 116 162M86 177Q100 182 114 177', '#7e8aa8', 4),
      ...eye(76, 92, 7),
      ...eye(124, 92, 7),
      fill(mirrored('M72 126C58 130 54 146 60 158C68 154 76 144 78 134Z'), '#ffffff'),
    ],
  },
  {
    name: 'Lion',
    shapes: () => [
      fill(
        ring(14, (w) => circle(100 + 60 * Math.cos(w / 57.3), 104 + 60 * Math.sin(w / 57.3), 26)),
        '#b3541e',
      ),
      fill(mirrored(circle(58, 62, 17)), '#f2b04a'),
      fill(mirrored(circle(58, 62, 9)), '#b3541e'),
      fill(circle(100, 106, 55), '#f7bf5c'),
      fill(ellipse(86, 128, 18, 15) + ellipse(114, 128, 18, 15), '#fff0cf'),
      ...eye(80, 98, 7),
      ...eye(120, 98, 7),
      fill('M86 112H114L100 128Z', '#5b2a18'),
      line('M100 126V136M84 140Q92 146 100 137Q108 146 116 140', '#5b2a18', 4),
    ],
  },
  {
    name: 'Frog',
    shapes: () => [
      fill(mirrored(circle(58, 60, 29)), '#4caf62'),
      fill(ellipse(100, 118, 80, 60), '#4caf62'),
      fill(ellipse(100, 142, 62, 34), '#cdeeb8'),
      fill(mirrored(circle(58, 58, 19)), '#ffffff'),
      fill(circle(60, 60, 10) + circle(140, 60, 10), '#1f2230'),
      fill(circle(64, 56, 3.5) + circle(144, 56, 3.5), '#ffffff'),
      line('M44 116C66 150 134 150 156 116', '#23693a', 7),
      fill(mirrored(circle(90, 100, 3)), '#23693a'),
      fill(mirrored(ellipse(38, 122, 11, 8)), '#ff9aa8', 0.8),
    ],
  },
  {
    name: 'Turtle',
    shapes: (colour) => [
      fill(ellipse(54, 154, 15, 24, 14) + ellipse(136, 154, 15, 24, -14), '#5a9a4c'),
      fill('M156 128C172 124 186 134 192 142C180 146 166 146 154 142Z', '#5a9a4c'),
      fill('M14 92C14 72 34 62 50 72C60 80 60 104 74 124L52 138C34 128 14 112 14 92Z', '#79bb66'),
      fill('M42 138C44 86 72 54 108 54C146 54 168 90 168 138Z', '#3f7a54'),
      fill(box(36, 130, 138, 16, 8), '#f0c56a'),
      fill('M88 76H124L134 104L106 122L78 104Z', colour.accent),
      fill(
        'M70 88L74 106L58 122H52C54 108 60 96 70 88ZM140 86L138 106L150 122H160C158 108 150 94 140 86Z',
        '#5e9c70',
      ),
      ...eye(32, 90, 6),
      line('M20 106Q30 112 40 108', '#35602c', 4),
    ],
  },
  {
    name: 'Whale',
    shapes: () => [
      line('M88 50C88 30 72 22 60 32M88 50C88 30 104 22 116 32', '#ffffff', 7),
      fill(
        'M14 122C16 78 52 56 92 58C132 60 148 96 164 104C172 92 160 76 150 68C166 62 178 70 180 82C184 70 194 66 206 70C206 92 194 106 186 114C184 156 146 178 96 178C46 178 14 160 14 122Z',
        '#3b7fd0',
      ),
      fill('M16 134C44 146 86 148 118 134C116 158 108 172 96 178C52 178 22 164 16 134Z', '#ffffff'),
      line(
        'M42 146C46 158 52 166 60 172M66 148C70 160 74 168 80 174M90 146C92 158 94 166 98 172',
        '#a9c6ea',
        4,
      ),
      ...eye(56, 114, 7),
      fill('M112 146C130 146 142 158 140 176C124 176 112 164 112 146Z', '#2a62a8'),
    ],
  },
  {
    name: 'Octopus',
    shapes: () => [
      line(
        'M58 122C42 146 40 168 22 172M76 134C66 158 70 178 54 190M100 136V192M124 134C134 158 130 178 146 190M142 122C158 146 160 168 178 172',
        '#c0467e',
        19,
      ),
      fill(
        'M100 22C146 22 164 56 158 92C154 116 146 138 100 138S46 116 42 92C36 56 54 22 100 22Z',
        '#dd5f97',
      ),
      fill(ellipse(76, 50, 15, 9, -30), '#ffffff', 0.35),
      fill(mirrored(circle(78, 90, 15)), '#ffffff'),
      fill(circle(80, 92, 8) + circle(120, 92, 8), '#1f2230'),
      line('M88 116Q100 126 112 116', '#7d2250', 5),
      fill(circle(134, 44, 5) + circle(146, 62, 4) + circle(122, 34, 3.5), '#c0467e'),
    ],
  },
  {
    name: 'Hedgehog',
    shapes: () => [
      fill(ellipse(120, 122, 58, 48), '#5a4034'),
      fill(
        ring(15, (w, i) => (i < 11 ? petal(112, 116, 30, 88, 14, w) : ''), -150),
        '#5a4034',
      ),
      fill(
        ring(12, (w, i) => (i < 9 ? petal(112, 116, 20, 68, 13, w) : ''), -140),
        '#7a5a48',
      ),
      fill(
        'M16 140C30 120 46 88 80 84C114 84 126 112 124 142C124 160 110 168 92 168H52C34 166 22 154 16 140Z',
        '#f0d2a8',
      ),
      fill(circle(94, 88, 14), '#dcb383'),
      fill(circle(18, 138, 9), '#2a1a22'),
      ...eye(62, 118, 7),
      line('M34 150Q46 158 58 152', '#8a6240', 4),
      fill(ellipse(72, 172, 13, 7) + ellipse(126, 172, 13, 7), '#dcb383'),
    ],
  },
  {
    name: 'Giraffe',
    shapes: () => [
      fill('M82 112H132L146 206H74Z', '#f3c053'),
      fill(
        'M88 146L106 138L112 160L94 170ZM118 150L136 146L140 172L122 176ZM84 182L106 178L108 206H80Z',
        '#a85f28',
      ),
      line('M84 44V22M116 44V22', '#c98a34', 8),
      fill(circle(84, 20, 8) + circle(116, 20, 8), '#6d3a18'),
      fill(mirrored(ellipse(48, 58, 22, 11, 20)), '#f3c053'),
      fill(
        'M100 36C130 36 136 60 130 84C134 108 126 134 100 134S66 108 70 84C64 60 70 36 100 36Z',
        '#f8cd6a',
      ),
      fill(ellipse(100, 114, 30, 21), '#fff0cf'),
      fill(mirrored(ellipse(90, 110, 4, 5)), '#8a5a2a'),
      line('M88 124Q100 130 112 124', '#8a5a2a', 4),
      ...eye(80, 72, 7),
      ...eye(120, 72, 7),
      fill('M92 40L108 40L104 56L96 56Z', '#a85f28'),
    ],
  },
  {
    name: 'Koala',
    shapes: () => [
      fill(mirrored(circle(42, 72, 35)), '#8f9bb0'),
      fill(mirrored(circle(44, 74, 20)), '#f0c4cf'),
      fill(ellipse(100, 108, 62, 60), '#a9b4c7'),
      fill(ellipse(100, 116, 16, 25), '#2a2f42'),
      fill(ellipse(95, 104, 4, 7, 20), '#ffffff', 0.5),
      ...eye(68, 98, 7),
      ...eye(132, 98, 7),
      line('M86 150Q100 158 114 150', '#5c667c', 5),
      fill(mirrored(ellipse(56, 126, 11, 7)), '#f0a9b8', 0.7),
    ],
  },
  {
    name: 'Rabbit',
    shapes: () => [
      fill(ellipse(70, 52, 18, 46, -10) + ellipse(130, 52, 18, 46, 10), '#f3ebe4'),
      fill(ellipse(70, 56, 9, 34, -10) + ellipse(130, 56, 9, 34, 10), '#f4a9b8'),
      fill(ellipse(100, 128, 60, 54), '#fbf6f1'),
      fill(ellipse(84, 146, 19, 15) + ellipse(116, 146, 19, 15), '#ffffff'),
      ...eye(74, 118, 8),
      ...eye(126, 118, 8),
      fill('M90 130H110L100 141Z', '#e8708c'),
      fill(box(92, 156, 16, 15, 3), '#ffffff'),
      line('M100 141V150M86 154Q93 160 100 151Q107 160 114 154', '#8c5a66', 4),
      line('M100 157V170', '#d9cfc8', 2),
    ],
  },
];
