/**
 * AGT-5177: the host side of the work-app format (docs/guides/work-apps.md). A work
 * app's selection bar posts its reference text from the sandboxed frame, because the
 * clipboard is unreliable on an opaque origin; the host checks the sender, then puts
 * the text into the chat composer and copies it.
 */
export const WORK_APP_REFERENCE_MESSAGE = 'agent-studio:work-app-reference';
export const WORK_APP_REFERENCE_MAX_LENGTH = 20_000;

/** Whether `html` carries the work-app data block `<script type="application/json" id="app-state">`. */
export function isWorkAppHtml(html: string): boolean {
  return /<script\b[^>]*\bid\s*=\s*["']?app-state["'\s>]/i.test(html);
}

/**
 * The reference text of a work-app message, or null for any other message. The text
 * must start with the format's `Reference to "` line and stay below the length cap.
 */
export function readWorkAppReference(data: unknown): string | null {
  if (!data || typeof data !== 'object') return null;
  const message = data as { type?: unknown; text?: unknown };
  if (message.type !== WORK_APP_REFERENCE_MESSAGE || typeof message.text !== 'string') return null;
  const text = message.text.trim();
  if (!text.startsWith('Reference to "') || text.length > WORK_APP_REFERENCE_MAX_LENGTH) return null;
  return text;
}
