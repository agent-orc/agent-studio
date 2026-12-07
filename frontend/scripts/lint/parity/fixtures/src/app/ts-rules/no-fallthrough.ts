export function steps(n: number): number {
  let total = 0;
  switch (n) {
    case 1:
      total++;
    case 2:
      total++;
      break;
    case 3:
      total++;
      // falls through
    default:
      total--;
  }
  return total;
}
