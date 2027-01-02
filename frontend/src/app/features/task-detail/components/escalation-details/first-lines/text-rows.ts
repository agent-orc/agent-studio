/** The vertical extent of one piece of text, in pixels from the top of its container. */
export interface TextExtent {
  readonly top: number;
  readonly bottom: number;
}

/**
 * The height that shows the first `limit` lines and ends between two lines, or null when the text has no more lines.
 * Pieces that stand side by side, such as a label and its value, are one line.
 */
export function heightOfFirstRows(pieces: readonly TextExtent[], limit: number): number | null {
  const rows: { top: number; bottom: number }[] = [];
  for (const piece of [...pieces].sort((a, b) => a.top + a.bottom - b.top - b.bottom)) {
    const row = rows.at(-1);
    if (row && (piece.top + piece.bottom) / 2 < row.bottom) {
      row.top = Math.min(row.top, piece.top);
      row.bottom = Math.max(row.bottom, piece.bottom);
    } else {
      rows.push({ top: piece.top, bottom: piece.bottom });
    }
  }
  const next = rows[limit];
  return next ? Math.floor((rows[limit - 1].bottom + next.top) / 2) : null;
}

/** Every visible piece of text below `container`, measured from its top. */
export function textExtents(container: HTMLElement): TextExtent[] {
  const origin = container.getBoundingClientRect().top;
  const walker = document.createTreeWalker(container, NodeFilter.SHOW_TEXT);
  const range = document.createRange();
  const extents: TextExtent[] = [];
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    // The content of a closed disclosure keeps its boxes, so visibility is asked for separately.
    if (!node.textContent?.trim() || !node.parentElement?.checkVisibility()) continue;
    range.selectNodeContents(node);
    for (const box of range.getClientRects())
      if (box.height > 0) extents.push({ top: box.top - origin, bottom: box.bottom - origin });
  }
  return extents;
}
