import { join, resolve } from 'node:path';
const unusedConst = 1;
export function fn(used: number, unusedArg: number, last: number): number {
  const { a, ...rest } = { a: 1, b: 2 };
  try {
    return used + last + a + Object.keys(rest).length;
  } catch (err) {
    return 0;
  }
}
export type Unused<T> = number;
export const path = join('a');
