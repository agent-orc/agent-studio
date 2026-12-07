export function bad(undefined: number): number {
  return undefined;
}
export function alsoBad(): number {
  const globalThis = 1;
  return globalThis;
}
export const good = (value: number): number => value;
