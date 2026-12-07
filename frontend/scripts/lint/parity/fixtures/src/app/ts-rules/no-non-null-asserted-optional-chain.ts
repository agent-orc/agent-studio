export const bad = (a?: { b: number }): number => a?.b!;
export const good = (a?: { b: number }): number | undefined => a?.b;
