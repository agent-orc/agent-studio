export function bad(work: () => void): void {
  try {
    work();
  } catch (e) {
    throw e;
  }
}
export function good(work: () => void, log: (e: unknown) => void): void {
  try {
    work();
  } catch (e) {
    log(e);
    throw e;
  }
}
