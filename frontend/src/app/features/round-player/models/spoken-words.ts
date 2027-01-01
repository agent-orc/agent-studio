/** Extra characters a voice rests for after a word. */
const FULL_STOP = 4;
const COMMA = 2;

export interface SpokenWord {
  readonly text: string;
  /** Where the word starts within its part, from 0 to 1. */
  readonly start: number;
}

function weight(word: string): number {
  // A closing quote or bracket may follow the mark.
  const mark = /([.,])["'”’)\]]*$/.exec(word)?.[1];
  return word.length + (mark === '.' ? FULL_STOP : mark === ',' ? COMMA : 0);
}

/** The words of a part, spread over its length by their number of characters. */
export function spokenWords(text: string): SpokenWord[] {
  const words = text.split(/\s+/).filter(Boolean);
  const total = words.reduce((sum, word) => sum + weight(word), 0);
  let before = 0;
  return words.map(word => {
    const start = before / total;
    before += weight(word);
    return { text: word, start };
  });
}

/** Index of the word that is spoken at a place from 0 to 1. */
export function wordAt(words: readonly SpokenWord[], place: number): number {
  return Math.max(0, words.filter(word => word.start <= place).length - 1);
}

/** Loudness from 0 to 1 at a place from 0 to 1. */
export function loudnessAt(levels: readonly number[], place: number): number {
  const level = levels[Math.min(levels.length - 1, Math.floor(place * levels.length))] ?? 0;
  return Math.min(100, Math.max(0, level)) / 100;
}
