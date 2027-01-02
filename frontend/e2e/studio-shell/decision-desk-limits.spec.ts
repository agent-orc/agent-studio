import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { attention, CARD, common, DELIVERY, deliveryDetail, known, openDesk, PROJECT } from '../fixtures/decision-desk';
import { setTheme } from '../helpers/theme';

test.setTimeout(240_000);

const SHA = 'c'.repeat(40);
const FILES = `/api/tasks/${CARD}/commits/${SHA}/files?project=${PROJECT}`;
const names = (count: number) => Array.from({ length: count }, (_, index) => `backend/Features/Release/Contract${index}.cs`);
const results = (count: number) => Array.from({ length: count }, (_, index) => ({ path: `capture-${index}.txt`, sizeBytes: 10,
  link: { label: `capture-${index}.txt`, href: `/api/tasks/${CARD}/results/capture-${index}.txt?project=${PROJECT}` } }));

test('a large delivery shows 50 entries and loads the rest on demand', async ({ context, page }) => {
  await common(context, attention(DELIVERY, 'human-review.ready', 'Validate the release manifest'));
  await context.route('**/api/operator/attention/detail', route => {
    const all = route.request().postDataJSON().allEntries === true;
    const detail = deliveryDetail('rev-1', ['accept', 'send-back']);
    return route.fulfill({ json: { ...detail, delivery: { ...detail.delivery,
      results: known(results(all ? 120 : 50)),
      commits: known([{ commit: { sha: SHA, shortSha: SHA.slice(0, 7), message: 'Regenerate the release contracts', files: names(50) },
        author: 'Release Author', fileCount: 1204, files: { label: 'Commit files', href: FILES } }]),
      totals: { results: 120, commits: 1, reviewAttempts: 0, followUps: 0, gapFindings: 0, gapTargets: 0, evidence: 1 },
    } } });
  });
  let fileReads = 0;
  await context.route('**' + FILES.replace('?', '\\?'), route => {
    fileReads++;
    return route.fulfill({ json: { sha: SHA, files: names(1204).map(path => ({ path, status: 'A', added: 1, removed: 0 })) } });
  });
  const problems: string[] = [];
  page.on('pageerror', error => problems.push(error.message));
  await openDesk(page);

  const files = page.locator('app-decision-commit-files');
  await files.getByRole('button', { name: '50 of 1,204 files' }).click();
  await expect(files.getByRole('listitem')).toHaveCount(50);
  await expect(page.getByText('Release Author')).toBeVisible();
  expect(fileReads).toBe(0);
  await expect(page.getByText('50 of 120 result files')).toBeVisible();
  const evidence = process.env.JOB_RESULTS_DIR;
  if (evidence) mkdirSync(evidence, { recursive: true });
  for (const [layout, width, height] of [['desktop', 1440, 900], ['phone', 390, 844]] as const) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await files.getByRole('button', { name: 'Show all 1,204 files' }).scrollIntoViewIfNeeded();
      if (evidence) await page.screenshot({ path: join(evidence, `decision-limits-${layout}-${theme}.png`) });
    }
  }

  // Still on the phone viewport: the load buttons are full touch targets.
  const loadFiles = files.getByRole('button', { name: 'Show all 1,204 files' });
  expect((await loadFiles.boundingBox())!.height).toBeGreaterThanOrEqual(44);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
  await files.getByRole('button', { name: 'Show all 1,204 files' }).click();
  await expect(files.getByRole('listitem')).toHaveCount(1204);
  expect(fileReads).toBe(1);
  await expect(files.getByText('All 1,204 files shown')).toBeFocused();
  const names1204 = files.getByRole('list');
  await names1204.press('End');
  await expect.poll(() => names1204.evaluate(list => list.scrollTop)).toBeGreaterThan(1000);

  await page.getByRole('button', { name: 'Show all 120 result files' }).click();
  await expect(page.getByRole('link', { name: 'capture-119.txt' })).toBeVisible();
  await expect(page.getByText('50 of 120 result files')).toHaveCount(0);
  await expect(page.getByText('All 120 result files shown')).toBeFocused();
  expect(problems).toEqual([]);
});
