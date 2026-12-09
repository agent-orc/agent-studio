import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { WorkbenchOverview } from '../../src/app/models/project-docs.model';
import { setTheme } from '../helpers/theme';

test('Documents opens the lifecycle board and reloads a shared board filter', async ({ page }, testInfo) => {
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  const results = process.env['JOB_RESULTS_DIR'];
  if (results) mkdirSync(results, { recursive: true });
  const imagePath = (name: string) => results ? join(results, name) : testInfo.outputPath(name);
  const round = process.env['DOCUMENT_BOARD_CAPTURE_ROUND'] ?? 'final';

  await page.emulateMedia({ reducedMotion: 'reduce' });
  await page.setViewportSize({ width: 1280, height: 900 });
  const overviewResponse = page.waitForResponse(response => new URL(response.url()).pathname === '/api/workbenches'
    && !new URL(response.url()).search && response.ok());
  await page.goto('/#/workbenches');
  const catalogue = await (await overviewResponse).json() as WorkbenchOverview;
  const columns = catalogue.columns!;
  expect(columns.map(column => column.id)).toEqual(['draft', 'proposed', 'in-delivery', 'current', 'archived']);
  expect(catalogue.kinds?.map(kind => kind.label)).toEqual(['Plan', 'Decision', 'Research', 'Guide', 'Story']);

  testInfo.annotations.push({ type: 'catalogue', description: `${catalogue.count} documents` });

  const view = page.getByRole('group', { name: 'Documents view', exact: true });
  await expect(view.getByRole('button', { name: 'List' })).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByTestId('workbench-overview-current-count')).toBeVisible();
  await setTheme(page, 'light');
  await page.screenshot({ path: imagePath('documents-list-before-board.png') });
  await view.getByRole('button', { name: 'Board' }).click();
  const board = page.getByTestId('document-board');
  const archive = board.getByRole('button', { name: /^Archived\b/ });
  await expect(archive).toHaveAttribute('aria-expanded', 'false');

  for (const column of columns) {
    const group = board.getByRole('region', { name: column.label, exact: true });
    const count = catalogue.items.filter(item => item.workbench.column === column.id).length;
    await expect(group.getByRole('heading', { level: 3 })).toHaveText(new RegExp(`^${column.label}\\s*${count}$`));
    await expect(group.getByRole('article')).toHaveCount(column.id === 'archived' ? 0 : count);
  }

  for (const width of [1280, 390]) {
    await page.setViewportSize({ width, height: width === 1280 ? 900 : 844 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect.poll(() => board.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      await page.screenshot({ path: imagePath(`documents-board-${round}-${width}-${theme}.png`) });
    }
  }

  await page.setViewportSize({ width: 1280, height: 900 });
  const draftWithCurrent = catalogue.items.find(({ workbench }) => workbench.column === 'draft'
    && catalogue.kinds?.find(kind => kind.id === workbench.kind)?.states.some(state => state.column === 'current'));
  expect(draftWithCurrent).toBeDefined();
  const draftCard = board.getByRole('article').filter({
    has: page.getByRole('button', { name: draftWithCurrent!.workbench.title, exact: true }),
  });
  const currentHeading = board.getByRole('region', { name: 'Current', exact: true }).getByRole('heading', { level: 3 });
  await draftCard.dragTo(currentHeading);
  const move = page.getByTestId('document-board-state-dialog');
  await expect(move).toBeVisible();
  await expect(move.getByRole('textbox', { name: 'Reason' })).toBeVisible();
  await expect(move.getByRole('button', { name: 'Save state' })).toBeDisabled();
  await page.keyboard.press('Escape');
  await expect(move).toHaveCount(0);
  await board.getByRole('button', { name: 'By kind', exact: true }).click();
  if (round === 'final') await page.screenshot({ path: imagePath('documents-board-by-kind-1280-dark.png') });
  const target = catalogue.items.find(item => item.workbench.valid && item.workbench.column !== 'archived'
    && item.workbench.key && item.workbench.kind)!;
  await board.getByRole('searchbox').fill(target.workbench.key!);
  const kindLabel = target.workbench.kindLabel!;
  await board.getByRole('group', { name: 'Kind', exact: true }).getByRole('button', {
    name: new RegExp(`^${kindLabel}\\b`),
  }).click();
  const url = page.url();
  expect(url).toContain('?board=');
  await page.reload();
  await expect(view.getByRole('button', { name: 'Board' })).toHaveAttribute('aria-pressed', 'true');
  await expect(board.getByRole('searchbox')).toHaveValue(target.workbench.key!);
  await expect(board.getByRole('button', { name: 'By kind', exact: true })).toHaveAttribute('aria-pressed', 'true');
  await expect(board.getByRole('button', { name: target.workbench.title, exact: true })).toBeVisible();
  expect(pageErrors).toEqual([]);
});
