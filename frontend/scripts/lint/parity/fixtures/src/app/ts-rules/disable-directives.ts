// eslint-disable-next-line @typescript-eslint/no-explicit-any -- suppressed finding
export const suppressed: any = 1;
// eslint-disable-next-line no-console
export const unusedDirective = 2;
/* eslint-disable no-debugger */
export function pause(): void {
  debugger;
}
/* eslint-enable no-debugger */
export const unsuppressed: any = 3; // eslint-disable-line no-var
