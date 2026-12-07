export const bad = (f: (...a: number[]) => number, args: number[]): number => f.apply(undefined, args);
export const good = (f: (...a: number[]) => number, args: number[]): number => f(...args);
