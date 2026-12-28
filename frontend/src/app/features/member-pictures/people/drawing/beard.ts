import type { FigureContext } from './figure-context';
import { filled, type Part } from './parts';

/** Beards that lie under the mouth. */
export function beard({ face, fit }: FigureContext): Part[] {
  switch (face.beard) {
    case 'Stubble':
      return [
        filled(
          'beard',
          'hair',
          fit(
            'M62 102C62 134 78 146 100 146C122 146 138 134 138 102C134 112 126 116 116 114C108 112 92 112 84 114C74 116 66 112 62 102Z',
          ),
          0.22,
        ),
      ];
    case 'Full beard':
      return [
        filled(
          'beard',
          'hair',
          fit(
            'M62 98C61 136 78 154 100 154C122 154 139 136 138 98C135 111 130 114 122 114C112 111 88 111 78 114C70 114 65 111 62 98Z',
          ),
        ),
      ];
    case 'Goatee':
      return [
        filled(
          'beard',
          'hair',
          fit('M86 131C90 127 110 127 114 131C117 146 110 156 100 158C90 156 83 146 86 131Z'),
        ),
      ];
    case 'Moustache':
    case 'None':
      return [];
  }
}

/** The moustache lies over the mouth. */
export const moustache = ({ face, fit }: FigureContext): Part[] =>
  face.beard === 'Moustache'
    ? [
        filled(
          'beard',
          'hair',
          fit(
            'M80 120C86 110 96 111 100 114C104 111 114 110 120 120C113 122 106 121 100 118C94 121 87 122 80 120Z',
          ),
        ),
      ]
    : [];
