/** What a coding card with web access may do, in the words of the card page and the run record (AGT-5655). */
export const WEB_AND_CHANGES_SENTENCE = 'This run may read the web and change files.';

/** The level a run record stores for such a run. The server writes it, see `RunWebAccess` in the contracts. */
const WEB_AND_CHANGES_LEVEL = 'web, may change files';

/**
 * Whether a run of this card may read the web and also change files. Only a
 * research run is kept from changing files, and the Gemini CLI has no switch for that.
 */
export function cardMayReadWebAndChangeFiles(
  card: { allowWebAccess?: boolean; mode?: string | null; cliType?: string | null },
): boolean {
  return card.allowWebAccess === true && (card.mode !== 'research' || card.cliType === 'gemini');
}

/** The plain sentence for a recorded level, or null when the level alone says enough. */
export function runWebAccessSentence(level: string | null | undefined): string | null {
  return level === WEB_AND_CHANGES_LEVEL ? WEB_AND_CHANGES_SENTENCE : null;
}
