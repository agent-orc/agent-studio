import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { WorkbenchOverview } from '../../src/app/models/project-docs.model';
import { studioProjectSlug } from '../../src/app/core/navigation/studio-project-slug.util';
import { setTheme } from '../helpers/theme';
import { openSidebarItem } from '../helpers/studio-nav';

test('Documents opens the workspace lifecycle board and reloads a shared board filter', async ({ page }, testInfo) => {
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  const results = process.env['JOB_RESULTS_DIR'];
  if (results) mkdirSync(results, { recursive: true });
  const imagePath = (name: string) => results ? join(results, name) : testInfo.outputPath(name);
  const round = process.env['DOCUMENT_BOARD_CAPTURE_ROUND'] ?? 'final';

  await page.emulateMedia({ reducedMotion: 'reduce' });
  await page.setViewportSize({ width: 1440, height: 900 });
  const overviewResponse = page.waitForResponse(response => new URL(response.url()).pathname === '/api/workbenches'
    && !new URL(response.url()).search && response.ok());
  await page.goto('/#/workbenches');
  const catalogue = await (await overviewResponse).json() as WorkbenchOverview;
  const columns = catalogue.columns!;
  expect(columns.map(column => column.id)).toEqual(['draft', 'proposed', 'in-delivery', 'current', 'archived']);
  expect(catalogue.kinds?.map(kind => kind.label)).toEqual(['Plan', 'Decision', 'Research', 'Guide', 'Story']);

  const view = page.getByRole('group', { name: 'Documents view', exact: true });
  await expect(view.getByRole('button', { name: 'Board' })).toHaveAttribute('aria-pressed', 'true');
  const board = page.getByTestId('document-board');
  const activeDocs = catalogue.items.filter(({ workbench }) => workbench.valid && workbench.column
    && workbench.column !== 'archived').length;
  expect(catalogue.items.some(({ workbench }) => workbench.column === 'archived')).toBe(true);
  await expect(page.getByTestId('studio-nav-count-documents')).toHaveText(String(activeDocs));
  await expect(page.getByTestId('documents-active-count')).toHaveText(`${activeDocs} active`);
  await expect(page.getByRole('heading', { name: 'Documents', level: 1, exact: true })).toHaveCount(1);

  for (const column of columns) {
    const group = board.getByRole('region', { name: column.label, exact: true });
    const count = catalogue.items.filter(item => item.workbench.column === column.id).length;
    if (column.id === 'draft' && count === 0) {
      await expect(board.getByTestId('document-board-draft-rail')).toBeVisible();
    } else {
      await expect(group.getByRole('heading', { level: 3 })).toHaveText(new RegExp(`^${column.label}\\s*${count}$`));
      await expect(group.getByRole('article')).toHaveCount(count);
    }
  }

  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 1440 ? 900 : 844 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect.poll(() => board.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      await page.screenshot({ path: imagePath(`documents-board-${round}-${width}-${theme}.png`) });
    }
  }

  await page.setViewportSize({ width: 1440, height: 900 });
  const archive = board.getByRole('button', { name: /^Archived\b/ });
  await expect(archive).toHaveAttribute('aria-expanded', 'true');
  await archive.click();
  await expect(archive).toHaveAttribute('aria-expanded', 'false');
  await archive.click();

  const target = catalogue.items.find(({ workbench }) => workbench.valid && workbench.column
    && workbench.column !== 'archived' && workbench.key && workbench.kind && !!workbench.openDecisionCount)!;
  expect(target).toBeDefined();
  const { workbench } = target;
  const cardsWithId = board.locator(`[data-document-id="${workbench.id}"]`);
  const cardInProject = (projectName: string) => {
    const projectText = projectName.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    return cardsWithId.filter({ has: page.getByText(new RegExp(`^${projectText}(?:$| · )`)) });
  };
  const card = cardInProject(target.projectName);
  await expect(card).toContainText(workbench.key!);
  await expect(card).toContainText(workbench.ownerTitle ?? workbench.owner ?? 'Unassigned');
  await expect(card.getByRole('time')).toHaveAttribute('datetime', workbench.updatedAtUtc);
  await expect(card.getByRole('progressbar')).toHaveAccessibleName(/cards done/);
  await expect(card).toContainText(`${workbench.openDecisionCount} open decision`);

  await board.getByRole('checkbox', { name: /^Decisions\b/ }).check();
  await board.getByRole('searchbox').fill(workbench.entryPath);
  await board.getByRole('group', { name: 'Kind', exact: true }).getByRole('button', {
    name: new RegExp(`^${workbench.kindLabel}\\b`),
  }).click();
  await expect(page).toHaveURL(/\?board=/);
  await page.reload();
  await expect(board.getByRole('searchbox')).toHaveValue(workbench.entryPath);
  await expect(board.getByRole('checkbox', { name: /^Decisions\b/ })).toBeChecked();
  await expect(card).toBeVisible();

  await card.getByRole('button', { name: `Detail for ${workbench.title}` }).click();
  await expect(page.getByTestId('workbench-viewer')).toBeVisible();
  expect(decodeURIComponent(page.url())).toContain(`/workbenches/${workbench.id}`);

  const project = studioProjectSlug(target.projectName);
  const other = { projectName: 'Second project', workbench };
  await page.route(/\/api\/workbenches(\?view=index)?$/, route => route.fulfill({
    json: { ...catalogue, count: catalogue.count + 1, items: [...catalogue.items, other] },
  }));
  const firstWorkspaceRequest = page.waitForRequest(request => new URL(request.url()).pathname === '/api/workbenches');
  await page.goto(`/#/projects/${project}/workbenches`);
  await page.reload();
  expect(new URL((await firstWorkspaceRequest).url()).searchParams.has('project')).toBe(false);
  await expect(board).toBeVisible();
  await expect(card.getByRole('button', { name: workbench.title, exact: true })).toBeVisible();
  await expect(cardInProject(other.projectName).getByRole('button', { name: workbench.title, exact: true })).toBeVisible();
  await expect(page.getByTestId('studio-nav-count-documents')).toHaveText(String(activeDocs + 1));
  await expect(page.getByTestId('documents-active-count')).toHaveText(`${activeDocs + 1} active`);

  await view.getByRole('button', { name: 'List' }).click();
  await expect(page.getByTestId('workbench-overview-scope')).toHaveText(target.projectName);
  await expect(page.getByTestId('workbench-overview-controls')).toBeVisible();
  await page.reload();
  await expect(view.getByRole('button', { name: 'List' })).toHaveAttribute('aria-pressed', 'true');

  await view.getByRole('button', { name: 'Wiki' }).click();
  const wiki = page.getByRole('region', { name: 'Repository Wiki folders' });
  await expect(wiki.getByRole('table')).toBeVisible();
  await wiki.getByRole('searchbox').fill('zzzz-no-wiki-folder');
  await expect(wiki.getByRole('status')).toContainText('No matching Wiki folders.');
  await wiki.getByRole('searchbox').clear();
  await expect(wiki.getByRole('link', { name: /^docs\// }).first()).toHaveAttribute('href', /\/wiki/);

  await openSidebarItem(page, 'documents');
  await expect(page).toHaveURL(/#\/workbenches\?board=1/);
  await expect(board).toBeVisible();
  expect(pageErrors).toEqual([]);
});
