import { join } from 'node:path';
import type { Page, Route } from '@playwright/test';
import { test, expect } from '../fixtures/dev-backend';
import { api } from '../helpers/api';
import { setSettledTheme } from '../helpers/theme';

test.setTimeout(180_000);

const evidence = process.env['JOB_RESULTS_DIR'];
const PASSED = 'Short check passed';
const FAILED = 'Short check failed. The card continues as a normal card.';

/**
 * AGT-5566, AGT-5567, AGT-5571: the card detail shows how far a quick change came. A quick change
 * needs a live version and a gate host, which the e2e backend has not, so the
 * mark is projected onto the real overview read and the record is answered here.
 */
async function projectMark(route: Route, id: string): Promise<void> {
  const response = await route.fetch();
  if (!response.ok() || !(response.headers()['content-type'] ?? '').includes('json')) {
    await route.fulfill({ response });
    return;
  }
  const body = await response.json();
  const quick = { target: 'beta', at: new Date().toISOString(), by: 'owner' };
  if (body?.data) body.data.quick = quick;
  const info = body?.info ?? body;
  if (info?.id === id) info.quick = quick;
  const headers = Object.fromEntries(Object.entries(response.headers())
    .filter(([name]) => !['content-encoding', 'content-length'].includes(name.toLowerCase())));
  await route.fulfill({ status: response.status(), headers, json: body });
}

async function capture(page: Page, name: string): Promise<void> {
  for (const [width, height] of [[1440, 900], [390, 844]] as const) {
    await page.setViewportSize({ width, height });
    const panel = page.getByTestId('quick-change-panel');
    await expect(panel).toBeVisible();
    for (const theme of ['light', 'dark'] as const) {
      await setSettledTheme(page, theme);
      // Start phone captures at the task header so longer reasons and links fit below it.
      if (width === 390) {
        await page.getByTestId('task-header').evaluate(header => header.scrollIntoView({ block: 'start', behavior: 'instant' }));
      }
      await panel.scrollIntoViewIfNeeded();
      // IntersectionObserver can round a fractional edge down by a pixel.
      await expect(panel).toBeInViewport({ ratio: 0.995 });
      if (evidence) await page.screenshot({ path: join(evidence, `quick-change-${name}-${width}-${theme}.png`) });
    }
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
    const box = await panel.boundingBox();
    expect(box!.x + box!.width).toBeLessThanOrEqual(width);
    // Name and width of a picture stay on one line, also below a narrow picture.
    for (const caption of await panel.getByTestId('quick-change-caption').all())
      expect((await caption.boundingBox())!.height).toBeLessThan(24);
    const row = panel.getByTestId('quick-change-pictures');
    if (await row.count()) expect(await row.evaluate((list) => list.scrollWidth - list.clientWidth)).toBeLessThanOrEqual(0);
  }
  await page.setViewportSize({ width: 1440, height: 900 });
}

test('the card detail follows a quick change through its short check, Beta and back, and in Master', async ({ page, devBackend }) => {
  void devBackend;
  const errors: string[] = [];
  page.on('pageerror', (error) => errors.push(error.message));
  page.on('console', (message) => {
    if (message.type() === 'error' && /NG[0-9]{4}/.test(message.text())) errors.push(message.text());
  });
  const [watchPath] = await api<Array<{ name: string; path: string }>>('/api/watch-paths');
  const id = `e2e-quick-change-${Date.now()}`;
  await api('/api/tasks', {
    method: 'POST',
    body: JSON.stringify({
      id, title: `Quick change fixture ${id.slice(-6)}`, watchPath: watchPath.path, agent: 'codex', cliType: 'codex',
      mode: 'coding', targetState: '1-preparation', fixture: false,
      summary: 'The board shows the card count in the lane header.',
      promptMarkdown: '## Goal\n\nThe lane header shows the card count.',
    }),
  });

  try {
    // The board of this very Studio stands in for the pictures of the short check.
    await page.goto('/');
    await expect(page.getByTestId('task-card').first()).toBeVisible({ timeout: 30_000 });
    const pictures: { name: string; width: number; body: Buffer }[] = [];
    for (const [width, height] of [[1440, 900], [390, 844]] as const) {
      await page.setViewportSize({ width, height });
      pictures.push({ name: `board-${width}.png`, width, body: await page.screenshot() });
    }
    await page.setViewportSize({ width: 1440, height: 900 });

    const startedAt = new Date(Date.now() - 95_000).toISOString();
    const states = [{ state: 'prepared', atUtc: startedAt }];
    let record: Record<string, unknown> = {
      state: 'waiting', states: [{ state: 'waiting', atUtc: startedAt }], reason: 'Beta would be 89 % sure. The next full check comes first.',
    };
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${id}(\\?|$)`), (route) => projectMark(route, id));
    await page.route(new RegExp(`/api/tasks/${id}/details/overview`), (route) => projectMark(route, id));
    await page.route(/\/deploy\/quick-changes\/[^/]+$/, (route) => route.fulfill({ json: record }));
    await page.route(/\/deploy\/quick-changes\/[^/]+\/pictures\//, (route) => route.fulfill({
      contentType: 'image/png',
      body: pictures.find((picture) => route.request().url().endsWith(picture.name))!.body,
    }));

    await page.goto(`/?job=${encodeURIComponent(id)}&watchPath=${encodeURIComponent(watchPath.path)}`);
    const state = page.getByTestId('quick-change-state');
    await expect(state).toHaveText('Quick change is waiting', { timeout: 30_000 });
    await expect(page.getByTestId('quick-change-reason')).toHaveText('Beta would be 89 % sure. The next full check comes first.');
    await expect(page.getByTestId('quick-change-time')).toHaveCount(0);
    await capture(page, 'waiting');
    record = { state: 'checking', states, check: { pictures: [] } };
    await expect(state).toHaveText('Short check is running', { timeout: 15_000 });
    await expect(page.getByTestId('quick-change-time')).toContainText(/^Started \d+m( \d+s)? ago$/);
    await capture(page, 'running');

    const shown = pictures.map(({ name, width }) => ({ name, width }));
    record = { state: 'check-green', states, check: { pictures: shown } };
    await expect(state).toHaveText(PASSED, { timeout: 15_000 });
    const items = page.getByTestId('quick-change-pictures').locator('li');
    await expect(items).toHaveCount(2);
    await expect(items.first()).toContainText('1440 px');
    await expect(items.last()).toContainText('390 px');
    await expect.poll(() => items.first().locator('img').evaluate((img: HTMLImageElement) => img.naturalWidth)).toBe(1440);
    await capture(page, 'passed');

    const live = { atUtc: new Date(Date.now() - 40_000).toISOString(), address: 'https://beta.example/' };
    record = { state: 'live', target: 'beta', states, check: { pictures: shown }, live };
    await page.reload();
    await expect(state).toHaveText(/^Live in Beta since .+, tests are still running$/, { timeout: 30_000 });
    const beta = page.getByRole('link', { name: 'Open Beta' });
    await expect(beta).toHaveAttribute('href', live.address);
    await beta.focus();
    await expect(beta).toHaveCSS('outline-style', 'solid');
    await beta.blur();
    await capture(page, 'live');
    record = { ...record, state: 'tested' };
    await expect(state).toHaveText('Live in Beta, all tests passed', { timeout: 15_000 });
    await capture(page, 'tested');
    record = { ...record, state: 'taken-back', reason: 'The build and test gate of this card is red.' };
    await page.reload();
    await expect(state).toHaveText('Taken back: The build and test gate of this card is red.', { timeout: 30_000 });
    await capture(page, 'taken-back');

    const master = { ...live, address: 'https://www.example/' };
    const reason = 'Wait until the active deployment in Master has finished.';
    record = { state: 'check-green', target: 'master', states, check: { pictures: shown }, reason };
    await page.reload();
    await expect(state).toHaveText(PASSED, { timeout: 30_000 });
    await expect(page.getByTestId('quick-change-reason')).toHaveText(reason);
    await capture(page, 'master-after');
    record = { state: 'live', target: 'master', states, check: { pictures: shown }, live: master };
    await expect(state).toHaveText(/^Live in Master since .+, tests are still running$/, { timeout: 15_000 });
    await expect(page.getByTestId('quick-change-reason')).toHaveCount(0);
    await expect(page.getByRole('link', { name: 'Open Master' })).toHaveAttribute('href', master.address);
    await expect(page.getByTestId('quick-change-in-beta')).toHaveCount(0);
    await capture(page, 'master-live');
    record = { ...record, state: 'tested', waitForBeta: true, inBeta: null };
    await expect(state).toHaveText('Live in Master, all tests passed', { timeout: 15_000 });
    await expect(page.getByTestId('quick-change-in-beta')).toHaveCount(0);
    record = { ...record, waitForBeta: false, inBeta: { releaseId: 'r2', atUtc: new Date().toISOString() } };
    await expect(page.getByTestId('quick-change-in-beta')).toHaveText(/^In Beta since .+$/, { timeout: 15_000 });
    await capture(page, 'master-in-beta');

    // AGT-5570: in Agent Studio itself the change waits for the program on its host, and Master has no link.
    record = { state: 'check-green', target: 'master', states, check: { pictures: shown }, reason: 'A deploy is running.' };
    await page.reload();
    await expect(state).toHaveText(PASSED, { timeout: 30_000 });
    await expect(page.getByTestId('quick-change-reason')).toHaveText('A deploy is running.');
    await capture(page, 'studio-master-waits');
    record = { state: 'live', target: 'master', states, check: { pictures: shown }, live: { atUtc: live.atUtc, address: null } };
    await expect(state).toHaveText(/^Live in Master since .+, tests are still running$/, { timeout: 15_000 });
    await expect(page.getByTestId('quick-change-link')).toHaveCount(0);
    await capture(page, 'studio-master-live');

    record = {
      state: 'check-red', states, reason: 'The step "pages" of the short check failed.',
      check: { failedStep: 'pages', pictures: shown.slice(1) },
    };
    await page.reload();
    await expect(state).toHaveText(FAILED, { timeout: 30_000 });
    await expect(page.getByTestId('quick-change-failed-step')).toHaveText('Failed step: pages');
    await expect(page.getByTestId('quick-change-reason')).toContainText('The step "pages"');
    await capture(page, 'failed');
    expect(errors).toEqual([]);
  } finally {
    await api(`/api/tasks/${encodeURIComponent(id)}?watchPath=${encodeURIComponent(watchPath.path)}`, { method: 'DELETE' })
      .catch(() => undefined);
  }
});
