export function sum(items: number[]): number {
  let total = 0;
  for (let i = 0; i < items.length; i++) total += items[i];
  for (let j = 0; j < items.length; j++) total += items[j] * j;
  return total;
}
