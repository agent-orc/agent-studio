import { expect, test, type Locator, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import * as path from 'node:path';
import { api } from '../helpers/api';
import { createJob, getJob, moveJob } from '../helpers/jobs';
import { toggleProjectChat } from '../helpers/studio-nav';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';

/**
 * AGT-5489: below 768 px one button with the name of the current page opens the
 * project navigation as a sheet, and the shell has no status bar. From 768 px
 * the rail and the status bar are as before. Runs on the isolated backend.
 */

const PHONE = { width: 390, height: 844 };
const DESKTOP = { width: 1440, height: 900 };
const RESULTS_DIR = path.join(process.env.JOB_RESULTS_DIR?.trim()
  ? path.resolve(process.env.JOB_RESULTS_DIR) : path.resolve('test-results'), 'phone-navigation');

interface Project { id: string; displayName: string; storageLocation: string; }

let project: Project;
let cardId: string;

test.beforeAll(async () => {
  mkdirSync(RESULTS_DIR, { recursive: true });
  const [watchPath] = await api<{ path: string }[]>('/api/watch-paths?includeFixtures=true');
  const projects = await api<Project[]>('/api/v1/projects');
  const found = projects.find(row => row.storageLocation === watchPath.path);
  if (!found) throw new Error('The isolated backend has no registered project.');
  project = found;
  cardId = (await createJob({
    id: `phone-nav-${Date.now()}`, title: 'Give the project pages names on the phone', watchPath: watchPath.path,
    targetState: '2-ready', mode: 'concept', requiresIntegration: false,
    fixture: false,
    promptMarkdown: '# Give the project pages names\n\nOne button opens the list of pages.',
  })).id;
  await expect.poll(() => getJob(cardId, watchPath.path).then(() => true, () => false)).toBe(true);
});

test.afterAll(async () => {
  if (cardId) await moveJob(cardId, project.storageLocation, '7-archive').catch(() => undefined);
});

async function open(page: Page, address: string, ready: Locator): Promise<void> {
  await page.goto(address);
  await expect(ready).toBeVisible({ timeout: 30_000 });
  await dismissDevErrorDialog(page);
}

async function openSettings(page: Page): Promise<void> {
  await open(page, `/#/projects/${project.id}/settings`, page.getByTestId('project-shell'));
}

/** A touch device without a route opens the phone view, unless the person chose the full Studio. */
test.beforeEach(({ page }) => page.addInitScript(() => localStorage.setItem('atp.studio.mobile.full-studio', '1')));

const menuButton = (page: Page) => page.getByTestId('project-phone-nav-button');
const sheet = (page: Page) => page.getByTestId('project-phone-nav-sheet');

async function openSheet(page: Page): Promise<void> {
  await menuButton(page).tap();
  await expect(sheet(page)).toBeVisible();
  await expect(page.getByTestId('project-phone-nav-close')).toBeFocused();
}

/** The sheet rises for a moment; wait for its resting place. */
async function settled(page: Page): Promise<void> {
  await page.evaluate(() => Promise.all(document.getAnimations()
    .filter(animation => animation.effect?.getComputedTiming().iterations !== Infinity)
    .map(animation => animation.finished.catch(() => undefined))));
}

/** Pull the sheet down with one finger; Playwright has no swipe of its own. */
async function pullDown(page: Page, distance: number): Promise<void> {
  await settled(page);
  const box = (await page.getByTestId('mobile-sheet').boundingBox())!;
  const session = await page.context().newCDPSession(page);
  const send = (type: 'touchStart' | 'touchMove' | 'touchEnd', y?: number) => session.send('Input.dispatchTouchEvent', {
    type, touchPoints: y === undefined ? [] : [{ x: 120, y }],
  });
  await send('touchStart', box.y + 10);
  for (let step = 1; step <= 8; step++) await send('touchMove', box.y + 10 + distance * step / 8);
  await send('touchEnd');
  await session.detach();
}

test.describe('phone', () => {
  test.use({ viewport: PHONE, hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

  test('one menu button lists the pages of the desktop navigation', async ({ page }) => {
    await page.setViewportSize(DESKTOP);
    await openSettings(page);
    const rail = page.getByTestId('project-shell-rail');
    const railPages = rail.locator('.tree-row[data-testid^="project-shell-rail-"]');
    await expect(railPages.first()).toBeVisible();
    await expect(menuButton(page)).toHaveCount(0);
    const desktop = (await railPages.allInnerTexts()).map(text => text.trim());
    const desktopGroups = (await rail.locator('.section-header__title').allTextContents()).map(text => text.trim());

    await page.setViewportSize(PHONE);
    await expect(menuButton(page)).toHaveText('Settings');
    await expect(rail).toHaveCount(0);
    await expect(page.getByTestId('project-shell-splitter')).toHaveCount(0);
    await openSheet(page);
    const rows = page.locator('[data-testid^="project-phone-nav-page-"]');
    expect((await rows.allInnerTexts()).map(text => text.trim())).toEqual(desktop);
    await expect(page.getByTestId('project-phone-nav-group')).toHaveText(desktopGroups);
    await expect(rows.locator('app-studio-icon')).toHaveCount(desktop.length);
    await expect(sheet(page).locator('[aria-current="page"]')).toHaveText('Settings');
    const heights = await rows.evaluateAll(list => list.map(row => row.getBoundingClientRect().height));
    expect(Math.min(...heights)).toBeGreaterThanOrEqual(44);
  });

  test('a page opens from the sheet and Back returns to the page before', async ({ page }) => {
    await openSettings(page);
    await openSheet(page);
    await page.getByTestId('project-phone-nav-page-security').tap();
    await expect(page.getByTestId('project-shell-panel-security')).toBeVisible();
    await expect(sheet(page)).toHaveCount(0);
    await expect(page).toHaveURL(new RegExp(`#/projects/${project.id}/security`));
    await expect(menuButton(page)).toHaveText('Security');
    await expect(menuButton(page)).toBeFocused();
    await page.goBack();
    await expect(page).toHaveURL(new RegExp(`#/projects/${project.id}/settings`));
    await expect(menuButton(page)).toHaveText('Settings');
    await expect(sheet(page)).toHaveCount(0);
  });

  test('the sheet closes in every way and returns the focus to the button', async ({ page }) => {
    await openSettings(page);
    const address = page.url();
    const closings: Record<string, () => Promise<unknown>> = {
      'back button': () => page.goBack(),
      'close button': () => page.getByTestId('project-phone-nav-close').tap(),
      'tap outside': () => page.getByTestId('mobile-sheet-backdrop').tap({ position: { x: 180, y: 30 } }),
      'swipe down': () => pullDown(page, 200),
      escape: () => page.keyboard.press('Escape'),
    };
    for (const [name, close] of Object.entries(closings)) {
      await test.step(name, async () => {
        await openSheet(page);
        await close();
        await expect(sheet(page)).toHaveCount(0);
        await expect(menuButton(page)).toBeFocused();
        expect(page.url()).toBe(address);
      });
    }
    await openSheet(page);
    await pullDown(page, 40);
    await expect(sheet(page)).toBeVisible();
  });

  test('scroll keys move the list only, and reduced motion opens it at once', async ({ page }) => {
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await openSettings(page);
    await openSheet(page);
    const panel = page.getByTestId('mobile-sheet');
    await expect(panel).toHaveCSS('animation-name', 'none');
    await expect(panel).toHaveCSS('transition-duration', '0s');
    const behind = () => page.getByTestId('project-shell-panel-settings').evaluate(element => element.scrollTop);
    const before = await behind();
    await page.keyboard.press('PageDown');
    await expect.poll(() => panel.evaluate(element => element.scrollTop)).toBeGreaterThan(0);
    expect(await behind()).toBe(before);
  });

  test('project chat stays reachable from More', async ({ page }) => {
    await open(page, '/#/board', page.getByTestId('studio-board'));
    await toggleProjectChat(page);
    await expect(page.getByTestId('orch-side-sheet')).toBeVisible();
  });

  for (const theme of ['light', 'dark'] as const) {
    test(`no status bar, no empty strip and no horizontal scrolling in ${theme}`, async ({ page }) => {
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
      const views: [string, string, Locator][] = [
        ['board', '/#/board', page.getByTestId('task-card').first()],
        ['card', `/?job=${encodeURIComponent(cardId)}&watchPath=${encodeURIComponent(project.storageLocation)}`,
          page.getByTestId('studio-task').locator('app-job-detail')],
        ['team', '/#/workspace/team', page.getByTestId('team-page')],
        ['menu-closed', `/#/projects/${project.id}/settings`, page.getByTestId('project-settings-title')],
      ];
      for (const [name, address, ready] of views) {
        await open(page, address, ready);
        await setTheme(page, theme);
        await expect(page.getByTestId('studio-statusbar'), name).toBeHidden();
        await expect(page.getByTestId('status-bar'), name).toBeHidden();
        expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth), `${name}: page width`).toBeLessThanOrEqual(0);
        const body = (await page.getByTestId('studio-body').boundingBox())!;
        expect(body.y + body.height, `${name}: the view ends at the screen edge`).toBeCloseTo(PHONE.height, 0);
        await settled(page);
        await page.screenshot({ path: path.join(RESULTS_DIR, `${name}-390-${theme}.png`) });
      }
      // Overview stands at the top of the list, so the picture shows the mark of the current page.
      await openSheet(page);
      await page.getByTestId('project-phone-nav-page-overview').tap();
      await expect(menuButton(page)).toContainText('Overview');
      await openSheet(page);
      await expect(page.getByTestId('project-phone-nav-page-overview')).toHaveAttribute('aria-current', 'page');
      await settled(page);
      await page.screenshot({ path: path.join(RESULTS_DIR, `menu-open-390-${theme}.png`) });
      expect(errors).toEqual([]);
    });
  }
});

test('navigation and status bar are unchanged at 1440 px, and return at 768 px', async ({ page }) => {
  await page.setViewportSize(DESKTOP);
  await openSettings(page);
  for (const { width, height } of [DESKTOP, { width: 768, height: 900 }]) {
    await page.setViewportSize({ width, height });
    await expect(page.getByTestId('project-shell-rail')).toBeVisible();
    await expect(page.getByTestId('project-shell-splitter')).toBeVisible();
    await expect(page.getByTestId('project-shell-rail-settings')).toHaveAttribute('aria-current', 'page');
    await expect(menuButton(page)).toHaveCount(0);
    const footer = (await page.getByTestId('studio-statusbar').boundingBox())!;
    expect(footer).toEqual({ x: 0, y: height - 30, width, height: 30 });
    await expect(page.getByTestId('status-bar-running')).toBeVisible();
    await expect(page.getByTestId('status-bar-review')).toBeVisible();
    await expect(page.getByTestId('orch-side-sheet-toggle')).toBeVisible();
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await settled(page);
      await page.screenshot({ path: path.join(RESULTS_DIR, `desktop-${width}-${theme}.png`) });
    }
  }
});
