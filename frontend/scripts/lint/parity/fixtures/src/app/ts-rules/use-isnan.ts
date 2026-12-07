export const bad = (x: number): boolean => x === NaN;
export const good = (x: number): boolean => Number.isNaN(x);
export function sw(x: number): number {
  switch (x) {
    case NaN:
      return 1;
    default:
      return 0;
  }
}
export const idx = (xs: number[]): number => xs.indexOf(NaN);
