/** Plain text for the phone reader: no Markdown marks, no tags, short paragraphs (AGT-5396). */

export interface ShortBlock {
  readonly kind: 'heading' | 'paragraph';
  readonly text: string;
}

const PARAGRAPH_SENTENCES = 2;
/** A number, a single letter or a short abbreviation before the stop does not end a sentence. */
const SENTENCE_END = /(?<!(?:^|[\s(])(?:\p{L}|\d+|e\.g|i\.e|z\. ?B|vs|bzw|ca|etc|No|Nr))[.!?](?=\s+["'(]?[\p{Lu}\p{N}])/gu;

export function plainText(markdown: string | null | undefined): string {
  return (markdown ?? '')
    .replace(/!\[[^\]]*\]\([^)]*\)/g, ' ')
    .replace(/\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/^[ \t]*(?:(?:#{1,6}|>|[-+*]|\d+\.)[ \t]+)+/gm, '')
    .replace(/<\/?[A-Za-z][^<>]*>/g, ' ')
    .replace(/[*`]|~~|(?<![\p{L}\p{N}])_{1,2}|_{1,2}(?![\p{L}\p{N}_])/gu, '')
    .replace(/\s+/g, ' ')
    .trim();
}

function sentences(text: string): string[] {
  const parts: string[] = [];
  let start = 0;
  for (const match of text.matchAll(SENTENCE_END)) {
    parts.push(text.slice(start, match.index + 1).trim());
    start = match.index + 1;
  }
  parts.push(text.slice(start).trim());
  return parts.filter(Boolean);
}

/** The first sentence of a longer text, for the line below an option. */
export function firstSentence(markdown: string | null | undefined): string {
  return sentences(plainText(markdown))[0] ?? '';
}

/** A summary as headings and paragraphs of at most two sentences. */
export function shortBlocks(markdown: string): ShortBlock[] {
  return markdown.split(/\n\s*\n|\n(?=\s*(?:#{1,6}|[-+*]|\d+\.)\s)|(?<=^\s*#{1,6}\s[^\n]*)\n/m).flatMap<ShortBlock>(part => {
    const text = plainText(part);
    if (!text) return [];
    if (/^\s*#{1,6}\s/.test(part)) return [{ kind: 'heading', text }];
    const all = sentences(text);
    return Array.from({ length: Math.ceil(all.length / PARAGRAPH_SENTENCES) }, (_, index) => ({
      kind: 'paragraph' as const,
      text: all.slice(index * PARAGRAPH_SENTENCES, (index + 1) * PARAGRAPH_SENTENCES).join(' '),
    }));
  });
}

/** Plain text that Markdown shows exactly as written. */
export function escapeMarkdown(text: string): string {
  return plainText(text).replace(/[\\`*_{}[\]<>#|~]/g, '\\$&').replace(/^(\d+)\./, '$1\\.').replace(/^([-+])/, '\\$1');
}
