export function run(n: number): number {
  let total = 0;
  for (let i = 0; i < n; i--) total += i;
  for (let j = 0; j < n; j++) total += j;
  return total;
}
