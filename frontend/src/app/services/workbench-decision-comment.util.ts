import type { WorkbenchDecisionResponse } from '../models/project-docs.model';

/**
 * The comment of a recorded answer (AGT-5555). The server keeps its text and
 * refuses a request that changes it; a new paragraph goes below it, and the
 * server writes the name and the time of that paragraph.
 */
export function recordedComment(response: WorkbenchDecisionResponse | null | undefined): string | null {
  return response && (response.selectedOptionIds.length > 0 || response.commentAt) ? response.comment?.trim() || null : null;
}

/** The comment to send: the recorded text, and below it what the person added. */
export function withAddedComment(recorded: string | null, added: string | null | undefined): string | null {
  return [recorded, added?.trim()].filter(Boolean).join('\n\n') || null;
}

/**
 * What a browser draft adds to the recorded text. A draft from before the last
 * paragraph was recorded adds nothing; a text of its own becomes a new paragraph.
 */
export function addedComment(recorded: string | null, draft: string | null | undefined): string | null {
  const text = draft?.trim() || null;
  if (!recorded || !text) return text;
  if (text === recorded || recorded.startsWith(`${text}\n`)) return null;
  return text.startsWith(`${recorded}\n`) ? text.slice(recorded.length).trim() : text;
}
