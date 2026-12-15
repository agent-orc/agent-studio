import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { expect, test } from '@playwright/test';
import { setTheme } from '../helpers/theme';

for (const theme of ['light', 'dark'] as const) {
  for (const width of [1440, 390]) {
    test(`presents member decisions at ${width}px in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      let choice: string | null = null;
      await page.route('**/api/decision-records/DEC-DF-3/resolve-chat-proposal', async route => {
        choice = route.request().postDataJSON().choice;
        await route.fulfill({ json: { id: 'DEC-DF-3', choice } });
      });
      await page.route('**/api/runner/**/orchestrator-chat', route => route.fulfill({ json: {
        turns: [{
          id: 'reply-1', ts: '2026-12-15T10:00:00Z', role: 'orchestrator',
          text: 'I reviewed the release checklist.',
          decisions: [
            { id: 'DEC-DF-1', mode: 'upward-only', leadHandle: '@release-lead' },
            { id: 'DEC-DF-2', mode: 'owner-only' },
            {
              id: 'DEC-DF-3', mode: 'owner-only', question: 'Change the release readiness goal?', choice,
              options: choice ? null : [{ id: 'approve', label: 'Approve' }, { id: 'reject', label: 'Reject' }],
            },
            { id: 'DEC-DF-4', mode: 'people-partner', question: 'Reduce the review cadence for Avery?' },
          ],
        }],
      } }));
      await page.goto('/', { waitUntil: 'domcontentloaded' });
      await setTheme(page, theme);
      await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
      await page.getByTestId('orch-side-sheet-toggle').click();
      const decisions = page.getByRole('region', { name: 'Team decisions' });
      await expect(decisions).toBeVisible();
      const raised = decisions.getByTestId('orch-chat-decision-DEC-DF-1');
      await expect(raised).toContainText('Raised to @release-lead');
      await expect(raised.getByRole('link')).toHaveAttribute('href', '#/decisions/DEC-DF-1');
      await expect(decisions.getByTestId('orch-chat-decision-DEC-DF-2')).toContainText('Waiting for the owner');
      await expect(decisions.getByTestId('orch-chat-decision-DEC-DF-4').getByRole('button')).toHaveCount(0);
      await expect(decisions.getByRole('button', { name: 'Approve' })).toHaveCount(1);

      const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
      mkdirSync(results, { recursive: true });
      await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
      await page.getByTestId('orch-side-sheet').screenshot({ path: resolve(results, `member-chat-${width}-${theme}.png`) });
      await decisions.getByRole('button', { name: 'Reject' }).click();
      await expect.poll(() => choice).toBe('reject');
      await expect(decisions.getByTestId('orch-chat-decision-DEC-DF-3')).toContainText('Rejected');
      await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
    });
  }
}
