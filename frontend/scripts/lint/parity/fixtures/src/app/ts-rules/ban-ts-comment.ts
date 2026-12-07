// @ts-ignore
export const a: number = 'x' as unknown as number;
// @ts-expect-error: fixture expects a type error here with an explanation
export const b: number = 'x';
// @ts-expect-error
export const c: number = 'y';
