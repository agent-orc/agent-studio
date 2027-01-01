/** Compact duration such as "45s", "4m 30s" or "2h 5m". */
export function formatInspectorDuration(ms: number): string {
  const seconds = Math.max(0, Math.round(ms / 1000));
  if (seconds < 60) return `${seconds}s`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return `${minutes}m ${seconds % 60}s`;
  const hours = Math.floor(minutes / 60);
  if (hours < 48) return `${hours}h ${minutes % 60}m`;
  return `${Math.floor(hours / 24)}d ${hours % 24}h`;
}

/** Whole percent of a fraction, such as "68%"; a non-zero share below 1 % reads "<1%". */
export function formatShare(fraction: number): string {
  const percent = Math.round(fraction * 100);
  return percent === 0 && fraction > 0 ? '<1%' : `${percent}%`;
}

/** Signed percent difference, such as "+12%" or "-9%". */
export function formatDelta(fraction: number): string {
  const percent = Math.round(fraction * 100);
  return percent > 0 ? `+${percent}%` : `${percent}%`;
}
