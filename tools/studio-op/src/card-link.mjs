/** Build a Studio link from the configured origin and a key returned by Studio. */
export function cardLink(origin, key) {
  if (!key) return null;
  return `${origin.replace(/\/$/, '')}/#/tasks/${encodeURIComponent(key)}`;
}
