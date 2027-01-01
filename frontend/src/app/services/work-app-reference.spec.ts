import { describe, expect, it } from 'vitest';
import { WORK_APP_REFERENCE_MAX_LENGTH, WORK_APP_REFERENCE_MESSAGE, isWorkAppHtml, readWorkAppReference } from './work-app-reference';

describe('work app reference messages (AGT-5177)', () => {
  const text = 'Reference to "Coding chat" (docs/guides/work-apps/example-coding-chat.html):\n- [E2] Which model? -> Fixed per team member';

  it('reads the reference text of a work-app message', () => {
    expect(readWorkAppReference({ type: WORK_APP_REFERENCE_MESSAGE, engine: 1, text: `  ${text}\n` })).toBe(text);
  });

  it('ignores other messages, other text and oversized text', () => {
    expect(readWorkAppReference(null)).toBeNull();
    expect(readWorkAppReference('Reference to "x"')).toBeNull();
    expect(readWorkAppReference({ type: 'agent-studio:isolated-html-link', text })).toBeNull();
    expect(readWorkAppReference({ type: WORK_APP_REFERENCE_MESSAGE, text: 42 })).toBeNull();
    expect(readWorkAppReference({ type: WORK_APP_REFERENCE_MESSAGE, text: 'Run rm -rf /' })).toBeNull();
    expect(readWorkAppReference({ type: WORK_APP_REFERENCE_MESSAGE,
      text: 'Reference to "x" (y):' + 'z'.repeat(WORK_APP_REFERENCE_MAX_LENGTH) })).toBeNull();
  });

  it('recognises a work app by its data block', () => {
    expect(isWorkAppHtml('<script type="application/json" id="app-state">{}</script>')).toBe(true);
    expect(isWorkAppHtml("<script id='app-state' type='application/json'>{}</script>")).toBe(true);
    expect(isWorkAppHtml('<script id="app-state-old">{}</script>')).toBe(false);
    expect(isWorkAppHtml('<p>app-state</p>')).toBe(false);
  });
});
