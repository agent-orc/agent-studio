const MOVES: Record<string, (panel: HTMLElement) => number> = {
  ArrowUp: () => -48,
  ArrowDown: () => 48,
  PageUp: panel => -panel.clientHeight,
  PageDown: panel => panel.clientHeight,
  Home: panel => -panel.scrollHeight,
  End: panel => panel.scrollHeight,
};

/**
 * DR-19: a panel that scrolls itself keeps its vertical scroll keys. Controls
 * that use the keys themselves (radio groups, text fields, selects) keep them;
 * Tab and Escape are never contained. Bind on the panel's `(keydown)`.
 */
export function containScrollKeys(event: KeyboardEvent): void {
  const move = MOVES[event.key];
  if (!move || event.altKey || event.ctrlKey || event.metaKey) return;
  const target = event.target as HTMLElement | null;
  if (target?.closest('input, textarea, select, [contenteditable="true"], [role="listbox"], [role="menu"], [role="tablist"]')) return;
  const panel = event.currentTarget as HTMLElement;
  if (panel.scrollHeight <= panel.clientHeight) return;
  event.preventDefault();
  event.stopPropagation();
  panel.scrollBy({ top: move(panel) });
}
