export function bad(): void {}
export function good(): void {
  // intentionally empty
}
export class Service {
  constructor(private readonly id: number) {}
  method(): void {}
}
export const arrow = (): void => {};
