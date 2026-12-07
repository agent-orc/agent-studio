export function bad(o?: { f: () => number }): number {
  return (o?.f)();
}
export function good(o?: { f: () => number }): number | undefined {
  return o?.f();
}
