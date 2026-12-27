import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { NOW, UNAVAILABLE, common, known, openDesk } from '../fixtures/decision-desk';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';

/**
 * AGT-5480: machines that lost the same provider sign-in are one entry in Needs
 * you, with a way to the first machine. The backend side is covered by
 * ProviderSignInRequestTests, the phone page by mobile-decide.spec.ts.
 */
const RESULTS = join(process.env.JOB_RESULTS_DIR ?? join(process.cwd(), 'test-results'), 'provider-sign-in');
const ID = 'provider.sign-in-required|si-1';
const TITLE = 'Sign in to Claude again on 2 machines';
const REASON = 'The Owner has to sign in to Claude again on agent-runner-01 (since 2026-12-27 08:50 UTC) and kori-1 '
  + '(since 2026-12-27 08:52 UTC). 12 waiting cards need Claude.';
const SINCE = new Date(Date.now() - 6 * 60_000).toISOString();
const host = (id: string) => ({ label: `Open ${id}`, href: `/workspace/settings/environment?host=${id}` });
const evidence = [host('agent-runner-01'), host('kori-1')];
const item = { id: ID, type: 'provider.sign-in-required', title: TITLE, project: null, cardKey: null, cards: [], reason: REASON,
  observedAt: SINCE, suggestedOperations: ['owner.decide'], isDecision: true, evidence };
const detail = {
  occurrenceId: ID, subjectKind: 'attention', subjectKey: ID, project: null, revision: 'r1', title: TITLE, owner: evidence[0], question: null,
  requester: UNAVAILABLE, whyNow: REASON, observedAt: SINCE, whatWaits: known([]), noAnswerOutcome: UNAVAILABLE, noAnswerAt: UNAVAILABLE,
  options: [], recommendation: UNAVAILABLE, permittedActions: [{ id: 'inspect', owner: evidence[0], requiresReason: false }],
  safeChoice: UNAVAILABLE, evidence, recordedChoice: UNAVAILABLE,
};

for (const theme of ['light', 'dark'] as const) {
  test(`one lost sign-in request names its machines and opens the first one in ${theme}`, async ({ page, context }) => {
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await context.route('**/hubs/**', route => route.abort());
    await context.route('**/api/**', route => route.fulfill({ json: [] }));
    await stubMockedStudioSession(page, { auth: true });
    const empty: readonly (readonly [string | RegExp, unknown])[] = [
      ['**/api/environment**', { isDev: false, devTools: {} }], [/\/api\/v1\/studio\/runner\/status(\?|$)/, { projects: {} }],
      ['**/api/projects/settings**', {}], ['**/api/clients/*/defaults**', {}],
      ['**/api/clients/*/telemetry**', { points: [], findings: [], window: '14d' }],
      ['**/api/cli/quota**', { at: NOW, ttlSeconds: 600, snapshots: [] }],
      ['**/api/runner/orchestrator-feed**', { entries: [], generatedAtUtc: NOW }],
      ['**/api/usage/cockpit*', { clis: [], runs: [], slots: [], sources: {}, cost: { currency: 'USD', todayUsd: null, weekUsd: null, projects: [] } }],
    ];
    for (const [url, json] of empty) await page.route(url, route => route.fulfill({ json }));
    await common(context, item);
    await context.route('**/api/operator/attention/detail', route => route.fulfill({ json: detail }));
    mkdirSync(RESULTS, { recursive: true });
    await page.setViewportSize({ width: 1280, height: 800 });
    await openDesk(page);
    await setTheme(page, theme);
    await expect(page.getByText(TITLE).first()).toBeVisible();
    await expect(page.getByText('12 waiting cards need Claude.').first()).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
    await page.screenshot({ path: join(RESULTS, `desk--${theme}.png`), animations: 'disabled' });
    const open = page.getByTestId('decision-owner-action');
    await expect(open).toHaveText('Open host');
    await open.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(RESULTS, `desk-action--${theme}.png`), animations: 'disabled' });

    await page.getByRole('button', { name: 'Attention shortcuts' }).click();
    const row = page.getByTestId('attention-row');
    await expect(row).toContainText('agent-runner-01');
    await page.screenshot({ path: join(RESULTS, `shortcuts--${theme}.png`), animations: 'disabled' });
    await page.setViewportSize({ width: 390, height: 844 });
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    await page.screenshot({ path: join(RESULTS, `shortcuts-390--${theme}.png`), animations: 'disabled' });
    await page.setViewportSize({ width: 1280, height: 800 });
    await row.getByTestId('attention-row-action').click();
    await expect(page).toHaveURL(/#\/workspace\/settings\/environment\?host=agent-runner-01/);
    expect(errors).toEqual([]);
  });
}
