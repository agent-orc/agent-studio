export interface ErrorDialogState {
  title: string;
  message: string;
  output: string;
  stackTrace: string | null;
  source: string | null;
  canOpenCliConfig: boolean;
  /** Set for an expected refusal; the dialog leads with its plain wording. */
  refusal?: ErrorDialogRefusal | null;
}

/** AGT-3624: plain wording of an expected refusal. */
export interface ErrorDialogRefusal {
  /** One plain sentence: why the action was refused. */
  sentence: string;
  /** What the operator can do next. */
  nextAction: string;
  /** AGT-5128: an override the dialog offers in place, with a written reason. */
  override?: ErrorDialogRefusalOverride | null;
}

/**
 * AGT-5128: an action that resolves the refusal with a written reason, such
 * as archiving a card whose delivery is not integrated. The caller owns the
 * request; the dialog owns the reason field and its feedback.
 */
export interface ErrorDialogRefusalOverride {
  /** Button that opens the reason field, e.g. "Archive anyway". */
  actionLabel: string;
  /** Label of the one-line reason field. */
  reasonPrompt: string;
  /** Button that sends the override. */
  submitLabel: string;
  /** The server's minimum reason length; a shorter trimmed reason sends nothing. */
  minReasonLength: number;
  /**
   * Sends the override with the trimmed reason. Resolves null on success,
   * which closes the dialog, or one plain sentence explaining the refusal.
   */
  submit: (reason: string) => Promise<string | null>;
}

export interface ErrorDialogOptions {
  title?: string;
  fallbackMessage?: string;
  source?: string;
  canOpenCliConfig?: boolean;
  output?: unknown;
  stackTrace?: string | null;
  refusal?: ErrorDialogRefusal | null;
  /** Action to refocus after the dialog closes, including when Escape closes it. */
  returnFocusSelector?: string;
}
