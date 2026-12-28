import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';

test.setTimeout(240_000);

// AGT-4760: the Owner lifts a develop stop that an environment fault caused, from Needs you.
const project = 'PROJ-002';
const observedAt = '2026-12-06T22:56:55Z';
const unavailable = { state: 'unavailable' };
const lift = { label: 'Lift develop stop: environment fault', href: `/api/projects/${project}/develop-check/lift-environment-stop` };
const item = {
  id: `post-merge.red-incident|${project}|962d4bf10feb910b|2026-12-06T20:56:55.0000000+00:00|`,
  type: 'post-merge.red-incident', title: `${project} · develop red for two hours`, project, cardKey: 'AGT-4761',
  cards: ['AGT-4761'], observedAt, suggestedOperations: [], isDecision: true,
  reason: 'Post-merge incident 962d4bf10feb910b since 2026-12-06 20:56 UTC. Failing tests: TestEnvelopeCanaryTests.',
  ownerOptions: [
    { id: 'KeepFixingForward', label: 'keep fixing forward', recommended: false },
    { id: 'LiftEnvironmentStop', label: 'lift the develop stop as an environment fault and measure the current tip again', recommended: true },
  ],
};

test('the Owner lifts an environment-fault stop after a reason and a second factor', async ({ context, page }) => {
  const errors: string[] = [];
  const lifts: unknown[] = [];
  let lifted = false;
  page.on('pageerror', error => errors.push(error.message));
  await context.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    connectionId: 'desk-fixture', connectionToken: 'desk-fixture', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
  } }));
  await context.routeWebSocket('**/hubs/v1/studio**', socket => socket.onMessage(message => {
    if (typeof message !== 'string') return;
    if (message.includes('"protocol":"json"')) socket.send('{}\u001e');
    if (message.includes('"type":6')) socket.send('{"type":6}\u001e');
  }));
  await context.route('**/api/usage/cockpit*', route => route.fulfill({ json: {
    clis: [], runs: [], slots: [], sources: {}, cost: { currency: 'USD', todayUsd: null, weekUsd: null, projects: [] },
  } }));
  await context.route('**/api/workbenches*', route => route.fulfill({ json: { items: [] } }));
  await context.route('**/api/operator/attention', route => route.fulfill({ json: {
    items: lifted ? [] : [item], count: lifted ? 0 : 1,
  } }));
  await context.route('**/api/operator/attention/detail', route => {
    const query = route.request().postDataJSON();
    const owner = { label: 'repair card', href: `/api/tasks/AGT-4761?project=${project}` };
    return route.fulfill({ json: {
      ...query, title: item.title, revision: '1', owner, observedAt, whyNow: item.reason,
      requester: unavailable, whatWaits: { state: 'known', value: [] }, noAnswerOutcome: unavailable,
      noAnswerAt: unavailable, options: item.ownerOptions.map(option => ({ id: option.id, label: option.label })),
      recommendation: { state: 'known', value: { optionId: 'LiftEnvironmentStop', reason: unavailable, provenance: owner } },
      permittedActions: [{ id: 'inspect', owner, requiresReason: false }, { id: 'lift-develop-stop', owner: lift, requiresReason: true }],
      safeChoice: unavailable, evidence: [owner], recordedChoice: unavailable,
    } });
  });
  await context.route('**/auth/step-up', route => route.fulfill({ status: 204 }));
  await context.route(`**${lift.href}`, route => {
    lifts.push(route.request().postDataJSON());
    lifted = true;
    return route.fulfill({ json: { runId: '213067d643674f17b3703bd4d0d661dc', tipSha: '2bc014b2'.padEnd(40, '0'),
      actor: 'owner', reason: 'kori-coding ran without the reference envelope', resolvedIncidents: ['962d4bf10feb910b'] } });
  });

  await page.goto('/', { waitUntil: 'domcontentloaded', timeout: 120_000 });
  await page.getByTestId('studio-attention-trigger').press('Enter', { timeout: 120_000 });
  await expect(page.getByRole('heading', { name: 'Decisions', exact: true })).toBeVisible();
  await page.getByTestId('decision-queue-row').filter({ hasText: item.title }).click();
  await expect(page.getByTestId('decision-question')).toHaveText(item.title);

  await page.getByTestId('develop-stop-lift').click();
  const verify = page.getByRole('button', { name: 'Verify and lift' });
  // No second factor and no lift before the Owner wrote a reason.
  await expect(page.getByTestId('develop-stop-lift-step-up')).toBeDisabled();
  await page.getByTestId('develop-stop-lift-reason').fill('kori-coding ran without the reference envelope');
  await page.getByTestId('develop-stop-lift-step-up').fill('123456');
  await expect(page.getByTestId('step-up-action')).toContainText('You confirm: lift the develop stop');
  await capture(page);
  await verify.click();

  await expect.poll(() => lifts).toEqual([{ reason: 'kori-coding ran without the reference envelope' }]);
  await expect(page.getByTestId('decision-queue-row')).toHaveCount(0);
  expect(errors).toEqual([]);
});

async function capture(page: Page): Promise<void> {
  const results = process.env.JOB_RESULTS_DIR;
  if (!results) return;
  mkdirSync(results, { recursive: true });
  const form = page.locator('app-develop-stop-lift');
  for (const [device, viewport] of [
    ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
  ] as const) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await form.evaluate(el => el.scrollIntoView({ block: 'center' }));
      expect(await form.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
      await page.screenshot({ path: join(results, `develop-stop-lift-${device}-${theme}.png`), animations: 'disabled' });
    }
  }
  await page.setViewportSize({ width: 1440, height: 900 });
}
