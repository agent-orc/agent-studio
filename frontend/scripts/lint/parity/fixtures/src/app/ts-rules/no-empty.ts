export function run(work: () => void): void {
  if (work) {
  }
  try {
    work();
  } catch {
  }
  try {
    work();
  } catch {
    // intentionally ignored
  }
}
