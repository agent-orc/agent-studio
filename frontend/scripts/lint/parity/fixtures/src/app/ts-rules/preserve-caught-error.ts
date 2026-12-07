export function bad(work: () => void): void {
  try {
    work();
  } catch (error) {
    throw new Error('failed: ' + String(error));
  }
}
export function good(work: () => void): void {
  try {
    work();
  } catch (error) {
    throw new Error('failed', { cause: error });
  }
}
