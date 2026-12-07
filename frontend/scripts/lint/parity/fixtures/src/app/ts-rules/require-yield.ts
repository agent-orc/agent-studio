export function* bad(): Generator<number> {
  return 1;
}
export function* good(): Generator<number> {
  yield 1;
}
