import { createHash } from 'node:crypto';
import { mkdirSync, utimesSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect, type Locator, type Page } from '@playwright/test';
import { api } from '../helpers/api';
import { createJob, getJob } from '../helpers/jobs';
import { openPane } from '../helpers/task-panes';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';
import type { SkillLibraryDetail } from '../../src/app/features/team-member-team/skill-library/skill-library.model';

/**
 * AGT-5262: card detail lists the Developer skills each attempt received, read
 * from the receipts in the card's results through the real backend route. A skill
 * links to its Skill library detail, and the library's card row links back.
 */
test.setTimeout(180_000);

const evidence = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'skill-receipts');

interface WatchPath { name: string; path: string }
interface Card { id: string; key: string; title: string; folderPath: string; projectName: string }

async function plantCard(watchPath: WatchPath, label: string): Promise<Card> {
  const title = `Skill receipts ${label}`;
  const created = await createJob({ title, watchPath: watchPath.path, targetState: '2-ready', mode: 'coding' });
  let info: Awaited<ReturnType<typeof getJob>> | null = null;
  for (let attempt = 0; attempt < 25 && !info; attempt++) {
    info = await getJob(created.id, watchPath.path).catch(() => null);
    if (!info) await new Promise(resolve => setTimeout(resolve, 200));
  }
  expect(info, `the backend indexed ${created.id}`).toBeTruthy();
  const record = info as unknown as { id: string; key?: string | null; folderPath: string; projectName: string };
  return { id: record.id, key: record.key ?? record.id, title, folderPath: record.folderPath, projectName: record.projectName };
}

/** Writes a receipt in the runner's format: `skill-selection-<sha256(attempt)[0..24]>-r<revision>.json`. */
function writeReceipt(card: Card, attemptId: string, revision: number, candidates: [string, string][], writtenAt: Date): void {
  const results = join(card.folderPath, 'results');
  mkdirSync(results, { recursive: true });
  const hash = createHash('sha256').update(attemptId, 'utf8').digest('hex').slice(0, 24);
  const path = join(results, `skill-selection-${hash}-r${revision}.json`);
  writeFileSync(path, JSON.stringify({
    selectionId: 'e2e-selection', taskKey: card.key, attemptId, mode: 'coding', roleId: 'developer', roleRevision: 'e2e',
    forecastId: null, forecastBaseSha: null, forecastConfidence: null, revision,
    candidates: candidates.map(([skillId, reason], index) => ({
      skillId, version: '1.0.0', contentDigest: createHash('sha256').update(skillId).digest('hex'),
      tokenCount: 1_100 + index * 350, reason,
    })),
  }, null, 2));
  // The route orders attempts by the write time of their receipts.
  utimesSync(path, writtenAt, writtenAt);
}

async function openCard(page: Page, card: Card): Promise<Locator> {
  await page.goto(`/#/tasks/${encodeURIComponent(card.key)}`);
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('task-header')).toBeVisible({ timeout: 30_000 });
  await openPane(page, 'relations', 30_000);
  const panel = page.getByTestId('skill-receipts-panel');
  await panel.scrollIntoViewIfNeeded();
  await expect(panel).toBeVisible({ timeout: 30_000 });
  return panel;
}

async function capture(page: Page, panel: Locator, name: string): Promise<void> {
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.mouse.move(0, 0);
    await panel.scrollIntoViewIfNeeded();
    await panel.screenshot({ path: join(evidence, `${name}-${theme}.png`), animations: 'disabled' });
  }
  await setTheme(page, 'light');
}

test('a card lists each attempt’s skills and links to the Skill library and back', async ({ page }) => {
  mkdirSync(evidence, { recursive: true });
  const errors: string[] = [];
  page.on('pageerror', failure => errors.push(failure.message));

  const [watchPath] = await api<WatchPath[]>('/api/watch-paths');
  expect(watchPath).toBeDefined();
  const card = await plantCard(watchPath, `with receipts ${Date.now()}`);
  const empty = await plantCard(watchPath, `without receipts ${Date.now()}`);
  const first = new Date(Date.now() - 3_600_000);
  writeReceipt(card, 'e2e-attempt-1', 1,
    [['studio/angular', 'included'], ['studio/dotnet', 'excluded-trigger'], ['studio/design', 'omitted-budget']], first);
  writeReceipt(card, 'e2e-attempt-1', 2,
    [['studio/angular', 'included'], ['studio/dotnet', 'extension'], ['studio/design', 'omitted-budget']],
    new Date(first.getTime() + 600_000));
  // AGT-5254: a later attempt whose included skill required another one.
  writeReceipt(card, 'e2e-attempt-2', 1,
    [['studio/dotnet', 'included'], ['fixture/core', 'required-by'], ['fixture/ui', 'excluded-dependency']],
    new Date(first.getTime() + 1_200_000));

  await page.setViewportSize({ width: 1440, height: 900 });
  const panel = await openCard(page, card);
  const initial = panel.getByTestId('skill-revision-1-r1');
  const extended = panel.getByTestId('skill-revision-1-r2');
  await expect(initial).toContainText('Revision 1 · selection at launch');
  await expect(extended).toContainText('Revision 2 · delivery check');
  await expect(initial.getByTestId('skill-reason-studio/dotnet')).toContainText('Omitted · no trigger path');
  await expect(extended.getByTestId('skill-reason-studio/dotnet')).toContainText('Extension');
  await expect(extended.getByTestId('skill-reason-studio/design')).toContainText('Omitted · over budget');
  await expect(extended.getByTestId('skill-entry-studio/angular')).toContainText('v1.0.0');
  await expect(extended.getByTestId('skill-entry-studio/angular')).toContainText('≈1,100 tokens');
  const required = panel.getByTestId('skill-revision-2-r1');
  await expect(required.getByTestId('skill-reason-fixture/core')).toContainText('Required');
  await expect(required.getByTestId('skill-reason-fixture/ui')).toContainText('Omitted · not required');
  expect(await panel.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
  await capture(page, panel, 'skill-receipts-desktop');

  // The library's usage comes from recorded version sets, which this card has no run for;
  // the real detail gets this card added so the way back can be followed.
  await page.route(url => url.pathname.endsWith('/skills/studio/angular'), async route => {
    const real = await route.fetch();
    const body = await real.json() as SkillLibraryDetail;
    body.usage = [{ projectId: 'e2e', projectName: card.projectName, cardKey: card.key, title: card.title,
      state: '2-ready', lastUsedUtc: new Date().toISOString(), runs: 1, versions: ['1.0.0'] }, ...body.usage];
    await route.fulfill({ response: real, json: body });
  });
  await extended.getByTestId('skill-link-studio/angular').click();
  await expect(page).toHaveURL(/#\/workspace\/team\/skills\?skill=studio%2Fangular/);
  const detail = page.getByTestId('skill-library').getByTestId('skill-detail');
  await expect(detail.getByRole('heading', { name: 'studio/angular', exact: true })).toBeVisible({ timeout: 30_000 });
  await detail.getByTestId(`skill-usage-card-${card.key}`).click();
  await expect(page.getByTestId('task-header')).toContainText(card.title, { timeout: 30_000 });
  await expect(page.getByTestId('skill-receipts-panel').getByTestId('skill-revision-1-r2')).toBeVisible({ timeout: 30_000 });

  const none = await openCard(page, empty);
  await expect(none.getByTestId('skill-receipts-empty')).toContainText('No skills delivered');
  await capture(page, none, 'skill-receipts-empty-desktop');

  await page.setViewportSize({ width: 390, height: 844 });
  const phone = await openCard(page, card);
  await expect(phone.getByTestId('skill-revision-1-r2')).toBeVisible();
  expect(await phone.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
  await capture(page, phone, 'skill-receipts-phone');

  expect(errors).toEqual([]);
});
