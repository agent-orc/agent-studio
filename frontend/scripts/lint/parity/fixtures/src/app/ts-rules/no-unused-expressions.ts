export function run(a: boolean, b: () => void): void {
  a && b();
  a ? b() : null;
  void b;
  b();
  'use strict';
}
