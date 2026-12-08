export const bad = <number>(1 as unknown);
export const good = (1 as unknown) as number;
export const literal = { a: 1 } as { a: number };
