export const flag = (x: number | null): boolean => (x ?? 1) === null;
export const good = (x: number | null): boolean => x === null;
export const bad = (x: object): boolean => !x == null;
