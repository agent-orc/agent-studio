import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { expect, test } from '@playwright/test';
import { installStreamedTurnBridge } from '../helpers/streamed-chat-turns';
import { setTheme } from '../helpers/theme';

/** AGT-5102: a member offers a handover, one click confirms it, and the divider stays in the transcript. */
for (const theme of ['light', 'dark'] as const) {
  for (const width of [1440, 390]) {
  test(`confirms a member handover with one click at ${width}px in ${theme}`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', message => {
      if (message.type() === 'error') errors.push(message.text());
    });
    const handover = {
      fromInstanceId: 'member-quality', toInstanceId: 'member-reliability',
      reason: 'The failing check is a deploy probe.', summary: 'The probe times out after 30 s on staging.',
      fromHandle: '@quinn-alpha', fromName: 'Quinn Alpha', toHandle: '@rhea-alpha', toName: 'Rhea Alpha',
    };
    const turns: Record<string, unknown>[] = [
      { id: 'user-1', ts: '2026-12-21T10:00:00Z', role: 'user', text: 'Why does the release check fail?' },
      {
        id: 'reply-1', ts: '2026-12-21T10:00:02Z', role: 'orchestrator',
        text: 'The release check fails in the deploy probe, which reliability owns.',
        memberInstanceId: 'member-quality', memberHandle: '@quinn-alpha', memberName: 'Quinn Alpha',
        memberRole: 'Quality lead', recipientReason: 'coverage', handover,
      },
    ];
    let sent: Record<string, unknown> | null = null;
    await page.route('**/api/runner/**/orchestrator-chat', async route => {
      if (route.request().method() !== 'POST') {
        await route.fulfill({ json: { turns } });
        return;
      }
      sent = route.request().postDataJSON();
      const reply = {
        id: 'reply-2', ts: '2026-12-21T10:00:06Z', role: 'orchestrator',
        text: 'I take over the deploy probe and will check the staging timeout first.',
        memberInstanceId: 'member-reliability', memberHandle: '@rhea-alpha', memberName: 'Rhea Alpha',
        memberRole: 'Reliability engineer', recipientReason: 'handover',
      };
      turns.push({ id: 'user-2', ts: '2026-12-21T10:00:04Z', role: 'user', text: sent!['text'], handover }, reply);
      await route.fulfill({ json: { reply } });
    });
    await installStreamedTurnBridge(page);

    await page.goto('/', { waitUntil: 'domcontentloaded' });
    await setTheme(page, theme);
    await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
    await page.getByTestId('orch-side-sheet-toggle').click();
    const conversation = page.getByTestId('orchestrator-conversation');
    await expect(conversation.getByText('@quinn-alpha proposes a handover: The failing check is a deploy probe.')).toBeVisible();
    const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
    mkdirSync(results, { recursive: true });
    await page.getByTestId('orch-side-sheet').screenshot({ path: resolve(results, `member-chat-handover-offer-${width}-${theme}.png`) });

    await conversation.getByRole('button', { name: 'Continue with @rhea-alpha' }).click();
    await expect.poll(() => sent).not.toBeNull();
    expect(sent!['handover']).toEqual({ turnId: 'reply-1' });
    expect(sent!['text']).toBe('Continue with @rhea-alpha.');

    const divider = conversation.getByTestId('conversation-handover-text');
    await expect(divider).toContainText('@quinn-alpha');
    await expect(divider).toContainText('@rhea-alpha');
    await expect(divider).toContainText('The failing check is a deploy probe.');
    await expect(conversation.getByText('I take over the deploy probe and will check the staging timeout first.')).toBeVisible();
    await expect(conversation.getByText('Rhea Alpha', { exact: true }).first()).toBeVisible();
    await expect(conversation.getByRole('button', { name: 'Continue with @rhea-alpha' })).toHaveCount(0);
    expect(await conversation.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);

    await page.getByTestId('orch-side-sheet').screenshot({ path: resolve(results, `member-chat-handover-${width}-${theme}.png`) });

    await page.reload({ waitUntil: 'domcontentloaded' });
    await setTheme(page, theme);
    await page.getByTestId('orch-side-sheet-toggle').click();
    await expect(page.getByTestId('conversation-handover-text')).toContainText('@rhea-alpha');
    await expect(page.getByText('I take over the deploy probe and will check the staging timeout first.')).toBeVisible();
    await page.getByTestId('orch-side-sheet').screenshot({ path: resolve(results, `member-chat-handover-reload-${width}-${theme}.png`) });
    await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
    expect(errors).toEqual([]);
  });
  }
}
