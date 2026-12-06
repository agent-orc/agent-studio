import { test, expect, type Page } from '@playwright/test';
import { join } from 'node:path';
import { api } from '../helpers/api';
import { createJob } from '../helpers/jobs';
import { setTheme } from '../helpers/theme';

const legacyTitle = 'Keep overnight build receipts';
const summaryTitle = 'Make build evidence easy to find';
const summary = 'Every completed build gets a receipt in the evidence folder. Operators can check the outcome before opening the full log. The current cleanup policy still applies.';
const brief = 'Store each completed build receipt in the existing evidence folder. Retain the current cleanup policy.';
const evidence = process.env['JOB_RESULTS_DIR'];

function capture(page: Page, name: string) {
  return evidence ? page.screenshot({ path: join(evidence, `task-summary-${name}.png`) }) : undefined;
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
    await expect(summarized.getByTestId('task-card-summary')).toHaveText(summary);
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
            await card.screenshot({ path: join(evidence, `task-summary-board-${kind}-${width}-${theme}.png`) });
          }
        }
      }
    }

    for (const [id, kind, expected] of [[summaryId!, 'summarized', summary], [legacyId, 'legacy', null]] as const) {
      await page.goto(detailUrl(id));
      const mobileOverview = page.getByTestId('detail-mobile-pane-overview');
      if (await mobileOverview.isVisible()) await mobileOverview.click();
      const disclosure = page.getByTestId('overview-agent-brief');
      await expect(disclosure).toHaveAttribute('aria-expanded', expected ? 'false' : 'true');
      if (expected) await expect(page.getByTestId('overview-summary')).toHaveText(expected);
      else await expect(page.getByTestId('overview-summary')).toHaveCount(0);
      for (const width of [390, 1440]) {
        await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
        for (const theme of ['light', 'dark'] as const) {
          await setTheme(page, theme);
          await expect(disclosure).toBeVisible();
          await capture(page, `overview-${kind}-${width}-${theme}`);
        }
      }
      if (expected) await disclosure.click();
      await expect(page.getByTestId('overview-agent-brief-body')).toContainText(brief);
    }

    await page.goto(detailUrl(summaryId!));
    await page.getByTestId('overview-summary-edit').click();
    await page.getByTestId('overview-summary-input').fill('Operators can find each build receipt from the evidence folder.');
    await page.getByRole('button', { name: 'Save summary', exact: true }).click();
    await expect(page.getByTestId('overview-summary')).toHaveText('Operators can find each build receipt from the evidence folder.');
    await page.getByTestId('overview-summary-edit').click();
    await page.getByTestId('overview-summary-input').fill('');
    await page.getByRole('button', { name: 'Save summary', exact: true }).click();
    await expect(page.getByTestId('overview-summary')).toHaveCount(0);
    await expect(page.getByTestId('overview-agent-brief')).toHaveAttribute('aria-expanded', 'true');
    const detail = await api<{ info: { summary: string | null }; promptMarkdown: string }>(taskUrl(summaryId!));
    expect(detail.info.summary).toBeNull();
    expect(detail.promptMarkdown).toBe(brief);
  } finally {
    await api(taskUrl(legacyId), { method: 'DELETE' });
    if (summaryId) await api(taskUrl(summaryId), { method: 'DELETE' });
  }
});
