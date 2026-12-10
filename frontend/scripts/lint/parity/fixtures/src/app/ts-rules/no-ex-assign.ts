export function wrap(work: () => void): unknown {
  try {
    work();
  } catch (e) {
    e = new Error('wrapped');
    return e;
  }
  return null;
}
