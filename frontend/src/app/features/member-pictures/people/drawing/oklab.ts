/** Colour mixing in OKLab, where equal steps look equally large. */

export type Lab = readonly [lightness: number, greenRed: number, blueYellow: number];

const toLinear = (value: number): number =>
  value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
const fromLinear = (value: number): number =>
  value <= 0.0031308 ? value * 12.92 : 1.055 * value ** (1 / 2.4) - 0.055;

/** The red, green and blue parts of a `#rrggbb` colour, from 0 to 255. */
export const hexToRgb = (hex: string): readonly [number, number, number] => [
  parseInt(hex.slice(1, 3), 16),
  parseInt(hex.slice(3, 5), 16),
  parseInt(hex.slice(5, 7), 16),
];

export const rgbToHex = (parts: readonly number[]): string =>
  `#${parts.map((part) => part.toString(16).padStart(2, '0')).join('')}`;

export function rgbToLab(red: number, green: number, blue: number): Lab {
  const r = toLinear(red / 255);
  const g = toLinear(green / 255);
  const b = toLinear(blue / 255);
  const l = Math.cbrt(0.4122 * r + 0.5363 * g + 0.0515 * b);
  const m = Math.cbrt(0.2119 * r + 0.6807 * g + 0.1074 * b);
  const s = Math.cbrt(0.0883 * r + 0.2817 * g + 0.63 * b);
  return [
    0.2105 * l + 0.7936 * m - 0.0041 * s,
    1.978 * l - 2.4286 * m + 0.4506 * s,
    0.0259 * l + 0.7828 * m - 0.8087 * s,
  ];
}

export const hexToLab = (hex: string): Lab => rgbToLab(...hexToRgb(hex));

export function labToHex([lightness, a, b]: Lab): string {
  const l = (lightness + 0.3963 * a + 0.2158 * b) ** 3;
  const m = (lightness - 0.1056 * a - 0.0639 * b) ** 3;
  const s = (lightness - 0.0895 * a - 1.2915 * b) ** 3;
  return rgbToHex(
    [
      4.0767 * l - 3.3077 * m + 0.231 * s,
      -1.2684 * l + 2.6098 * m - 0.3413 * s,
      -0.0042 * l - 0.7034 * m + 1.7076 * s,
    ].map((part) => Math.round(255 * Math.min(1, Math.max(0, fromLinear(Math.max(0, part)))))),
  );
}

/** Mixes two colours. A share of 0 gives the first one, a share of 1 the second one. */
export function mix(first: string, second: string, share: number): string {
  const from = hexToLab(first);
  const to = hexToLab(second);
  const part = (i: 0 | 1 | 2) => from[i] + (to[i] - from[i]) * share;
  return labToHex([part(0), part(1), part(2)]);
}

export const darker = (hex: string, share: number): string => mix(hex, '#10131f', share);
export const lighter = (hex: string, share: number): string => mix(hex, '#ffffff', share);

/** The brightness of a colour from 0 to 1. */
export const luminance = (red: number, green: number, blue: number): number =>
  0.2126 * toLinear(red / 255) + 0.7152 * toLinear(green / 255) + 0.0722 * toLinear(blue / 255);
