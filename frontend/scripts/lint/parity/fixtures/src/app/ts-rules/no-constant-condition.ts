export function loop(read: () => boolean): number {
  let n = 0;
  if (true) n++;
  while (true) {
    if (read()) break;
    n++;
  }
  for (;;) {
    if (read()) break;
  }
  do { n++; } while (false);
  return n;
}
