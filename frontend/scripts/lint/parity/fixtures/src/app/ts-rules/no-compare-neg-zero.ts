export const isNeg = (x: number): boolean => x === -0;
export const isZero = (x: number): boolean => Object.is(x, -0);
