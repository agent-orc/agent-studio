/** What the person has entered for a question and not sent yet. */
export interface DecideDraft {
  readonly selected: readonly string[];
  /** An instruction, or the answer in the person's own words. */
  readonly words: string;
  /** Null until the person opens the comment. */
  readonly comment: string | null;
}
