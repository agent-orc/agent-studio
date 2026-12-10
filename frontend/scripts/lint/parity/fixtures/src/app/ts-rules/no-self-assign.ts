export function touch(state: { a: number }, b: number): number {
  b = b;
  state.a = state.a;
  state.a = b;
  return b;
}
