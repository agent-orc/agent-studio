export function patch(): void {
  // @ts-expect-error fixture writes a read-only global
  Object = null;
  undefined = 1;
  const local = 1;
  void local;
}
