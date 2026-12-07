export const bad = (x: unknown): boolean => { if (!!x) return true; return false; };
export const good = (x: unknown): boolean => !!x;
export const alsoBad = (x: unknown): boolean => Boolean(!!x);
