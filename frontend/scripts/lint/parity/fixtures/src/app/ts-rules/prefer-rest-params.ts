export function bad(): unknown[] {
  return Array.from(arguments);
}
export function counted(): number {
  return arguments.length;
}
export function good(...args: unknown[]): number {
  return args.length;
}
