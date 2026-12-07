export function bad<T extends unknown>(x: T): T {
  return x;
}
export function good<T extends string>(x: T): T {
  return x;
}
