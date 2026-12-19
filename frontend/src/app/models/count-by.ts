export interface CountRow {
  readonly label: string;
  readonly count: number;
}

/** Counts items by label, largest first, then by label; every item lands in one row (R3). */
export function countBy<T>(items: readonly T[], label: (item: T) => string): CountRow[] {
  const counts = new Map<string, number>();
  for (const item of items) {
    const key = label(item);
    counts.set(key, (counts.get(key) ?? 0) + 1);
  }
  return [...counts].map(([key, count]) => ({ label: key, count }))
    .sort((a, b) => b.count - a.count || a.label.localeCompare(b.label, 'en'));
}
