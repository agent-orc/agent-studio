export function total(items: number[]): number {
  let sum = 0;
  let fixed = 2;
  for (const item of items) sum += item;
  let { a, b } = { a: 1, b: 2 };
  b++;
  return sum + fixed + a + b;
}
