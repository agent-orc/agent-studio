import { expect, test, type Page } from '@playwright/test';
import { join } from 'node:path';
import { api } from '../helpers/api';
import { setTheme } from '../helpers/theme';

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce' });

async function openBoard(page: Page) {
  const [project] = await api<{ name: string; path: string }[]>('/api/watch-paths');
  expect(project).toBeDefined();
  const now = Date.now();

  function card(key: string, title: string, state: string, order: number) {
    const id = 'task-fixture-' + order;
    const enteredLaneAt = new Date(now - (order * 31 + 90) * 60_000).toISOString();
    return {
      id, key, title, state, order, taskKey: project.path + '::' + id,
      projectName: project.name, watchPath: project.path,
      folderPath: project.path + '/' + state + '/' + id,
      enteredLaneAt, createdAt: enteredLaneAt, lastActivity: enteredLaneAt,
      agent: 'claude', cliType: 'claude', model: 'claude-opus-4-7',
      taskType: 'feature', tags: [],
    };
  }

  const prep = {
    ...card('QA-124', 'Explain the workspace rollout in the operator handbook', '1-preparation', 2),
    commit: { sha: 'a1b2c3d4', message: 'A prior commit belongs in the task detail' },
    tags: ['handbook'],
  };
  const reviewing = {
    ...card('QA-128', 'Verify branch selection in the release view', '4-auto-review', 6),
    model: 'gpt-5.4', agent: 'codex', cliType: 'codex',
    outcomeIssue: { kind: 'product-failure', severity: 'warn', label: 'Product failure',
      summary: 'The release view presents the wrong branch.' },
  };
  const active = card('QA-126', 'Keep the selected project after navigation', '3-progress', 4);
  const parked = card('QA-129', 'Check the review receipt after a runner resumes', '5e-escalated', 7);
  const grouped = {
    backlog: [card('QA-123', 'Map project ownership for archived work', '0-backlog', 1)],
    preparation: [prep, card('QA-130', 'Add an account recovery checklist', '1-preparation', 8)],
    ready: [card('QA-125', 'Track review starts in the activity feed', '2-ready', 3)],
    progress: [{ ...active, execution: { status: 'running', startedAt: active.enteredLaneAt,
      model: active.model, processId: 1234 } },
      card('QA-127', 'Preserve the active filters when the list refreshes', '3-progress', 5)],
    autoReview: [reviewing], review: [reviewing],
    escalated: [{ ...parked, parkedBlocker: { blockerType: 'operator-decision',
      parkedAt: parked.enteredLaneAt, reason: 'Choose which receipt the summary should display.' } }],
    humanReview: [card('QA-131', 'Surface the delivery result in the run summary', '5-human-review', 9)],
    completed: [card('QA-132', 'Clarify the merge readiness check', '6-completed', 10)],
    archive: [card('QA-133', 'Update the first-run checklist', '7-archive', 11)],
  };

  await page.route('**/api/v1/studio/board**', route => route.fulfill({ json: grouped }));
  await page.route('**/api/tasks/acceptance-readiness', route => route.fulfill({
    status: 503,
    json: { message: 'Readiness is temporarily unavailable.' },
  }));
  await page.addInitScript(() => localStorage.setItem('collapsedLanes', '["0-backlog"]'));
  await page.goto('/#/board');
  await expect(page.getByTestId('board-open-sum')).toBeVisible();
  await expect(page.getByTestId('lane-5-human-review').getByTestId('task-card')).toBeVisible();
}

test('filters by key, title and model in Board and List and opens New card', async ({ page }) => {
  await openBoard(page);
  const viewBar = page.getByTestId('studio-viewbar');
  await expect(viewBar.getByRole('heading', { name: 'Taskboard', exact: true })).toBeVisible();
  await expect(page.getByTestId('studio-project-picker-trigger')).toBeVisible();
  const search = viewBar.getByRole('searchbox', { name: 'Filter key, title or model' });
  await expect(search).toBeVisible();
  const cards = page.getByTestId('task-card');
  const matches = [
    { query: ' qA-124 ', title: 'Explain the workspace rollout' },
    { query: 'RELEASE VIEW', title: 'Verify branch selection' },
    { query: 'gpt-5.4', title: 'Verify branch selection' },
  ];
  for (const { query, title } of matches) {
    await search.fill(query);
    await expect(cards).toHaveCount(1);
    await expect(cards).toContainText(title);
  }
  await expect.poll(() => new URL(page.url()).searchParams.get('q')).toBe('gpt-5.4');

  await page.getByTestId('board-view-list').click();
  const list = page.getByTestId('studio-board-list');
  await expect(list.getByText('Verify branch selection in the release view')).toBeVisible();
  await expect(list.getByText('Explain the workspace rollout in the operator handbook')).toHaveCount(0);
  await page.reload();
  await expect(search).toHaveValue('gpt-5.4');
  await search.clear();
  await expect(list.getByText('Explain the workspace rollout in the operator handbook')).toBeVisible();
  await page.getByTestId('board-view-board').click();
  await expect(cards.filter({ hasText: 'Explain the workspace rollout' })).toBeVisible();

  await viewBar.getByRole('button', { name: /New card/ }).click();
  const dialog = page.getByRole('dialog').filter({ has: page.getByTestId('create-dialog-header') });
  await expect(dialog.getByRole('textbox', { name: 'Title' })).toBeFocused();
  await dialog.getByRole('button', { name: 'Close', exact: true }).click();
  await expect(dialog).toHaveCount(0);
});

test('shows compact cards, complete lane labels and a quiet readiness retry', async ({ page }, testInfo) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await openBoard(page);
  for (const group of ['backlog', 'active', 'decide']) {
    await expect(page.getByTestId('lane-group-' + group)).toBeVisible();
  }
  await expect(page.getByTestId('board-finished-sum')).toHaveText('1 completed · 1 archived');
  const review = page.getByTestId('lane-4-auto-review');
  await expect(review.getByRole('heading', { name: 'Auto review', exact: true })).toBeVisible();
  await expect(review.getByTestId('task-card-compact-reason')).toHaveText('Product failure');
  const escalation = page.getByTestId('lane-5e-escalated');
  await expect(escalation.getByTestId('task-card-escalation-reason')).toContainText('Choose which receipt');
  await expect(page.getByTestId('acceptance-readiness-error')).toBeVisible();
  const retry = page.getByTestId('acceptance-readiness-refresh');
  const retryResponse = page.waitForResponse(response => response.url().endsWith('/api/tasks/acceptance-readiness'));
  await retry.click();
  expect((await retryResponse).status()).toBe(503);
  await expect(page.getByTestId('acceptance-readiness-error')).toBeVisible();

  const card = page.getByTestId('task-card').filter({ hasText: 'Explain the workspace rollout' });
  await expect(card).toHaveAttribute('data-compact', 'true');
  await expect(card.getByTestId('task-card-key')).toHaveText('QA-124');
  await expect(card.getByTestId('task-card-lane-age')).toBeVisible();
  await expect(card.getByTestId('task-card-effective-model')).toBeVisible();
  await expect(card.getByTestId('task-card-tags')).toHaveCount(0);
  await expect(card.getByTestId('task-card-commit')).toHaveCount(0);
  expect((await card.boundingBox())!.height).toBeLessThan(112);

  for (const width of [1024, 1440]) {
    await page.setViewportSize({ width, height: 900 });
    for (const name of ['Taskboard', 'Human review', 'Accepted']) {
      const heading = page.getByRole('heading', { name, exact: true });
      const label = name === 'Taskboard' ? heading.locator('span').last() : heading;
      await expect(heading).toBeVisible();
      expect(await label.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
    }
    const button = await page.getByTestId('studio-board-add-task').boundingBox();
    expect(button!.x + button!.width).toBeLessThanOrEqual(width);
  }

  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({
      path: join(process.env.JOB_RESULTS_DIR ?? testInfo.outputDir, `taskboard-${theme}.png`),
      animations: 'disabled',
    });
  }
  expect(errors).toEqual([]);
});
