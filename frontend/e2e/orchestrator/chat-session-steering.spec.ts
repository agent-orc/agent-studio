import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { expect, test } from '@playwright/test';
import { setTheme } from '../helpers/theme';

// The demo stack has no admitted provider sign-in. Replay the session API
// contract here; ChatSessionRuntimeTests exercises the CLI sessions (TM-12).
for (const theme of ['light', 'dark'] as const) {
  test(`hands a queued message to the running session turn in ${theme}`, async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 960 });
    const turnId = 'running-session';
    const at = new Date().toISOString();
    const text = 'Focus on the migration risks first.';
    const item = { id: 'steer-1', queuedAt: at, request: { text } };
    const later = { id: 'later', queuedAt: at, request: { text: 'Then list the owners.' } };
    let steered = false;
    let completed = false;
    const pageErrors: string[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    const context = (url: string) => decodeURIComponent(new URL(url).pathname.split('/api/runner/')[1].split('/orchestrator-chat')[0]);
    await page.route('**/api/runner/**/orchestrator-chat', route => route.fulfill({ json: {
      turns: [
        { id: 'question', role: 'user', ts: at, text: 'Review the release plan.' },
        // TM-12: the message the CLI read is stored as a user turn before the answer that covers it.
        ...(completed ? [
          { id: 'steered', role: 'user', ts: new Date(Date.parse(at) + 500).toISOString(), text },
          {
            id: 'reply', role: 'orchestrator', ts: new Date(Date.parse(at) + 1000).toISOString(),
            text: 'The migration risks are documented.',
          },
        ] : []),
      ],
    } }));
    await page.route('**/api/runner/**/orchestrator-chat/follow-ups', route => route.fulfill({ json: {
      contextKey: context(route.request().url()), runningTurnId: completed ? null : turnId, steer: !completed,
      items: completed ? [] : steered ? [later] : [item, later],
    } }));
    await page.route('**/api/runner/**/orchestrator-chat/follow-ups/steer-1/send-now', route => {
      steered = true;
      return route.fulfill({ status: 202, json: {
        contextKey: context(route.request().url()), turnId, status: 'running', stoppedTurnId: null, sessionSend: true,
      } });
    });
    await page.route('**/api/runner/**/orchestrator-chat/turns/running-session/events?*', route => {
      const url = route.request().url();
      const contextKey = context(url);
      const after = Number(new URL(url).searchParams.get('after') ?? 0);
      const events = [
        { type: 'turn.session', seq: 1, kind: 'session', status: 'steer', label: 'Steer available' },
        { type: 'step.started', seq: 2, stepId: 'read', kind: 'command', label: 'Read release checklist' },
      ].map(event => ({ ...event, contextKey, turnId, at }));
      return route.fulfill({ json: {
        contextKey, turnId, status: 'running', lastSeq: events.length, droppedEvents: 0,
        events: events.filter(event => event.seq > after),
      } });
    });
    await page.goto('/');
    await setTheme(page, theme);
    const sheet = page.getByTestId('orch-side-sheet');
    if (!await sheet.isVisible()) await page.getByTestId('orch-side-sheet-toggle').click();
    const conversation = sheet.getByTestId('conversation-view');
    await expect(conversation).toContainText('Review the release plan.');
    await sheet.getByTestId('chat-queue-item').filter({ hasText: text }).getByTestId('chat-queue-send-now').click();
    // Send now took only the chosen message into the running turn; the other one stays queued.
    await expect(sheet.getByTestId('chat-queue-item')).toHaveCount(1);
    await expect(sheet.getByTestId('chat-queue-item')).toContainText(later.request.text);
    await expect(conversation).toContainText('Review the release plan.');
    expect(steered).toBe(true);
    const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
    mkdirSync(results, { recursive: true });
    await sheet.screenshot({ path: resolve(results, `session-steering-${theme}.png`) });
    await page.setViewportSize({ width: 390, height: 900 });
    await expect(sheet.getByTestId('chat-queue-item')).toContainText(later.request.text);
    expect(await conversation.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    await sheet.screenshot({ path: resolve(results, `session-steering-phone-${theme}.png`) });

    completed = true;
    await page.setViewportSize({ width: 1440, height: 960 });
    await page.reload();
    if (!await sheet.isVisible()) await page.getByTestId('orch-side-sheet-toggle').click();
    await expect(conversation.getByText(text, { exact: true })).toHaveCount(1);
    await expect(conversation).toContainText('The migration risks are documented.');
    await sheet.screenshot({ path: resolve(results, `session-steering-history-${theme}.png`) });
    expect(pageErrors).toEqual([]);
  });
}
