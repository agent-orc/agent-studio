export function run(items: number[]): number {
  let n = 0;
  unused: for (const item of items) n += item;
  used: for (const item of items) {
    if (item > 1) break used;
  }
  return n;
}
