import { signal } from '@angular/core';
import { highlightBlock } from '../beautiful-results/highlight-lazy';
import { splitHighlightedLines } from '../source-viewer/source-highlight';

const CHUNK = 50;
/** A longer part (minified code) keeps its plain text, so colouring never blocks the page. */
const MAX_CHARACTERS = 20_000;

/**
 * Colours the lines of one file in parts, and only the parts that were asked
 * for. Each part is read together with the one before it, so a comment or a
 * text that started above keeps its colour.
 */
export class CodeHighlighter {
  private readonly parts = signal<ReadonlyMap<number, readonly string[]>>(new Map());
  private readonly asked = new Set<number>();

  constructor(private readonly lines: readonly string[], private readonly language: string | null) {}

  /** The coloured HTML of a line, or null while only its plain text is known. */
  html(index: number): string | null {
    return this.parts().get(Math.floor(index / CHUNK))?.[index % CHUNK] ?? null;
  }

  request(start: number, end: number): void {
    if (!this.language) return;
    for (let part = Math.floor(start / CHUNK); part * CHUNK < end; part++) {
      if (this.asked.has(part)) continue;
      this.asked.add(part);
      void this.colour(part);
    }
  }

  private async colour(part: number): Promise<void> {
    const start = part * CHUNK;
    const lead = Math.max(0, start - CHUNK);
    const lines = this.lines.slice(lead, start + CHUNK);
    const text = lines.join('\n');
    if (text.length > MAX_CHARACTERS) return;
    const { html } = await highlightBlock(text, this.language);
    const coloured = splitHighlightedLines(html).slice(start - lead);
    this.parts.update(parts => new Map(parts).set(part, coloured));
  }
}
