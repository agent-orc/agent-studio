export function compute(input: number): number {
  let value = input * 2;
  value = 3;
  let kept = input;
  if (input > 1) kept = 4;
  return value + kept;
}
