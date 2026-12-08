export const bad = (a: { b?: number } | null): number => a!!.b!;
export const good = (a: { b?: number } | null): number => a!.b!;
