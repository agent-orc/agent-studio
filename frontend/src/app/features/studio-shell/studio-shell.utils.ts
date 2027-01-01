/** Canonicalise project storage paths across slash styles and case. */
export function normalizeStorage(path: string): string {
  return path.replace(/[\\/]+/g, '/').replace(/\/+$/, '').toLowerCase();
}
