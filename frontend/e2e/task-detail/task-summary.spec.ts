import { test, expect, type Page } from '@playwright/test';
import { join } from 'node:path';
import { api } from '../helpers/api';
import { createJob, moveJob } from '../helpers/jobs';
import { openPaneTab } from '../helpers/task-panes';
import { setTheme } from '../helpers/theme';

const legacyTitle = 'Keep overnight build receipts';
const summaryTitle = 'Make build evidence easy to find';
const summary = 'Every completed build gets a receipt in the evidence folder. Operators can check the outcome before opening the full log. The current cleanup policy still applies.';
const shortVersion = 'Find the outcome of each build without reading the full log.';
const brief = 'Store each completed build receipt in the existing evidence folder. Retain the current cleanup policy.';
const evidence = process.env['JOB_RESULTS_DIR'];

function capture(page: Page, name: string) {
  return evidence ? page.screenshot({ animations: 'disabled', path: join(evidence, `task-summary-${name}.png`) }) : undefined;
}

test('creates and edits a summary and shows the right brief disclosure for both cards', async ({ page }) => {
  test.setTimeout(120_000);
  const [project] = await api<Array<{ path: string; name: string }>>('/api/watch-paths');
  const { id: legacyId } = await createJob({
    title: legacyTitle, watchPath: project.path, promptMarkdown: brief, targetState: '1-preparation', fixture: false,
  });
  const taskUrl = (id: string) => '/api/tasks/' + encodeURIComponent(id) + '?watchPath=' + encodeURIComponent(project.path);
  const detailUrl = (id: string) => '/?job=' + encodeURIComponent(id) + '&watchPath=' + encodeURIComponent(project.path);
  let summaryId: string | undefined;
  try {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto('/');
    await setTheme(page, 'light');
    await page.getByRole('button', { name: /add task/i }).first().click();
    await page.getByTestId('create-project-select').selectOption(project.path);
    await page.getByTestId('create-lane-1-preparation').click();
    await page.getByTestId('create-title').fill(summaryTitle);
    await page.getByTestId('create-short-version').fill(shortVersion);
    await page.getByTestId('create-summary').fill(summary);
    await page.getByTestId('create-prompt').fill(brief);
    await capture(page, 'create');
    const createResponse = page.waitForResponse(response =>
      new URL(response.url()).pathname === '/api/tasks' && response.request().method() === 'POST');
    await page.getByTestId('create-submit').click();
    const created = await createResponse;
    const receipt = await created.text();
    expect(created.ok(), receipt).toBe(true);
    summaryId = (JSON.parse(receipt) as { id: string }).id;

    const cards = page.getByTestId('task-card');
    const summarized = cards.filter({ hasText: summaryTitle });
    const legacy = cards.filter({ hasText: legacyTitle });
    await expect(summarized.getByTestId('task-card-summary')).toHaveText(shortVersion);
    await expect(legacy).toBeVisible();
    await expect(legacy.getByTestId('task-card-summary')).toHaveCount(0);

    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      if (width === 390) {
        await page.goto('/');
        await page.getByRole('combobox', { name: 'Board lane' }).selectOption({ label: 'Preparation' });
      }
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        for (const [card, kind] of [[summarized, 'summarized'], [legacy, 'legacy']] as const) {
          await expect(card).toBeVisible();
          if (evidence) {
            await card.screenshot({ animations: 'disabled', path: join(evidence, `task-summary-board-${kind}-${width}-${theme}.png`) });
          }
        }
      }
    }

    for (const [id, kind, expected] of [[summaryId!, 'summarized', summary], [legacyId, 'legacy', null]] as const) {
      await page.goto(detailUrl(id));
      await openPaneTab(page, 'overview');
      const disclosure = page.getByTestId('overview-agent-brief');
      await expect(disclosure).toHaveAttribute('aria-expanded', 'false');
      await expect(page.getByTestId('overview-summary')).toHaveCount(0);
      if (expected) await expect(page.getByTestId('detail-short-version')).toHaveText(shortVersion);
      for (const width of [390, 1440]) {
        await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
        for (const theme of ['light', 'dark'] as const) {
          await setTheme(page, theme);
          await expect(disclosure).toBeVisible();
          await capture(page, `overview-${kind}-${width}-${theme}`);
        }
      }
      await page.getByTestId('overview-summary-toggle').click();
      if (expected) await expect(page.getByTestId('overview-summary')).toHaveText(expected);
      await disclosure.click();
      await expect(page.getByTestId('overview-agent-brief-body')).toContainText(brief);
    }

    await page.goto(detailUrl(summaryId!));
    await openPaneTab(page, 'overview');
    await page.getByTestId('overview-summary-toggle').click();
    await page.getByTestId('overview-summary-edit').click();
    await page.getByTestId('overview-summary-input').fill('Operators can find each build receipt from the evidence folder.');
    await page.getByRole('button', { name: 'Save summary', exact: true }).click();
    await expect(page.getByTestId('overview-summary')).toHaveText('Operators can find each build receipt from the evidence folder.');
    await page.getByTestId('overview-summary-edit').click();
    await page.getByTestId('overview-summary-input').fill('');
    await page.getByRole('button', { name: 'Save summary', exact: true }).click();
    await expect(page.getByTestId('overview-summary')).toHaveCount(0);
    await expect(page.getByTestId('overview-agent-brief')).toHaveAttribute('aria-expanded', 'false');
    const detail = await api<{ info: { summary: string | null }; promptMarkdown: string }>(taskUrl(summaryId!));
    expect(detail.info.summary).toBeNull();
    expect(detail.promptMarkdown).toBe(brief);
  } finally {
    await api(taskUrl(legacyId), { method: 'DELETE' });
    if (summaryId) await api(taskUrl(summaryId), { method: 'DELETE' });
  }
});

test('shows the requested action before opening any text on a delivered card', async ({ page }) => {
  test.setTimeout(120_000);
  const [project] = await api<Array<{ path: string }>>('/api/watch-paths');
  const watchPath = project.path;
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => {
    if (message.type() === 'error') errors.push(message.text());
  });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  const title = 'Keep build receipts with the results';
  const action = 'Please answer the owner’s question before accepting the change.';
  const created = await api<{ id: string }>('/api/tasks', {
    method: 'POST',
    body: JSON.stringify({ title, watchPath, agent: 'claude', cliType: 'claude', requiresIntegration: false,
      targetState: '2-ready', promptMarkdown: brief, summary, fixture: false,
      shortVersion: 'Each build will leave a receipt so people can check whether it passed.' }),
  });
  const taskUrl = '/api/tasks/' + encodeURIComponent(created.id) + '?watchPath=' + encodeURIComponent(watchPath);
  const detailUrl = '/?job=' + encodeURIComponent(created.id) + '&watchPath=' + encodeURIComponent(watchPath);
  try {
    for (const lane of ['ready', 'review']) {
      if (lane === 'review') {
        await moveJob(created.id, watchPath, '5-human-review');
        await api(taskUrl.replace('?', '/short-version?'), { method: 'PUT',
          body: JSON.stringify({ shortVersion: 'Build receipts are now easy to find. ' + action }) });
      }
      await page.setViewportSize({ width: 1400, height: 900 });
      await page.goto('/?q=' + encodeURIComponent(title) + '#/board');
      const boardCard = page.getByTestId('task-card').filter({ hasText: title });
      await expect(boardCard.getByTestId('task-card-summary')).toContainText(
        lane === 'ready' ? 'Each build will leave a receipt' : action);
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        if (evidence) {
          await boardCard.screenshot({ animations: 'disabled', path: join(evidence, 'short-board-' + lane + '-1400-' + theme + '.png') });
        }
      }
      for (const width of [1400, 390]) {
        await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
        await page.goto(detailUrl);
        const text = page.getByTestId('detail-short-version');
        await expect(text).toContainText(lane === 'ready' ? 'Each build will leave a receipt' : action);
        await expect(text).toBeInViewport();
        await expect(page.getByTestId('task-header')).toBeVisible();
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
        if (lane === 'review') {
          await expect(page.getByTestId('task-header').getByRole('button', { name: 'Accept', exact: true })).toBeVisible();
        }
        await expect(page.getByTestId('overview-summary')).toHaveCount(0);
        await expect(page.getByTestId('overview-agent-brief-body')).toHaveCount(0);
        await expect(page.getByTestId('protocol-beautiful-results')).toHaveCount(0);
        if (width === 1400) await expect(page.getByTestId('full-result')).toHaveAttribute('aria-expanded', 'false');
        for (const theme of ['light', 'dark'] as const) {
          await setTheme(page, theme);
          // The theme and detail both animate. Capture the settled colours even on fast hosts.
          await page.evaluate(async () => {
            await document.fonts.ready;
            await Promise.allSettled(document.getAnimations()
              .filter(animation => Number.isFinite(animation.effect?.getComputedTiming().endTime))
              .map(animation => animation.finished));
          });
          await capture(page, 'final-' + lane + '-' + width + '-' + theme);
        }
        await openPaneTab(page, 'overview');
        const toggle = page.getByTestId('overview-summary-toggle');
        await expect(toggle).toHaveAttribute('aria-expanded', 'false');
        await toggle.focus();
        await page.keyboard.press('Enter');
        await expect(page.getByTestId('overview-summary')).toHaveText(summary);
        const agentBrief = page.getByTestId('overview-agent-brief');
        await expect(agentBrief).toHaveAttribute('aria-expanded', 'false');
        await agentBrief.focus();
        await page.keyboard.press('Space');
        await expect(page.getByTestId('overview-agent-brief-body')).toContainText(brief);
        await expect(page.getByTestId('overview-summary')).toHaveText(summary);
        if (lane === 'review') {
          await toggle.scrollIntoViewIfNeeded();
          for (const theme of ['light', 'dark'] as const) {
            await setTheme(page, theme);
            await capture(page, 'reading-' + width + '-' + theme);
          }
        }
        if (width === 1400) {
          await page.getByTestId('full-result').click();
          await expect(page.getByTestId('full-result')).toHaveAttribute('aria-expanded', 'true');
        }
      }
    }
    expect(errors).toEqual([]);
  } finally {
    await moveJob(created.id, watchPath, '7-archive');
  }
});
