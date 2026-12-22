import { test, expect, type Page } from '@playwright/test';
import * as fs from 'fs';
import * as path from 'path';
import { api } from '../helpers/api';

/**
 * AGT-5177: a work app renders in the Wiki's sandboxed frame; selecting a decision
 * option and copying the reference puts the text into the chat composer and on the
 * clipboard, because the frame's opaque origin cannot use the clipboard itself.
 */
interface WatchPath { name: string }

const REL_PATH = 'guides/work-apps/example-coding-chat.html';
const ARTIFACT_PATH = path.resolve(__dirname, '..', '..', '..', 'docs', REL_PATH);
const EXPECTED_REFERENCE = [
  'Reference to "Coding chat" (docs/guides/work-apps/example-coding-chat.html):',
  '- [E2] Which model does the chat use? -> Fixed per team member',
  '- [C2] Example project X1 prepared',
  'Note: X1 first, as decided in E7',
].join('\n');

function slugFor(name: string): string {
  return name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
}

async function routeWiki(page: Page, projectName: string, html: string): Promise<void> {
  const encodedProject = encodeURIComponent(projectName);
  await page.route(`**/api/projects/${encodedProject}/wiki/tree`, route => route.fulfill({
    status: 200, contentType: 'application/json',
    body: JSON.stringify({
      projectName, baseDir: '/repo/docs', exists: true,
      root: [{
        name: 'guides', title: 'guides', relPath: 'guides', type: 'folder',
        children: [{
          name: 'work-apps', title: 'work-apps', relPath: 'guides/work-apps', type: 'folder',
          children: [{
            name: 'example-coding-chat.html', title: 'Coding chat', relPath: REL_PATH, type: 'html', children: [],
          }],
        }],
      }],
    }),
  }));
  await page.route(`**/api/projects/${encodedProject}/wiki/pulse**`, route => route.fulfill({
    status: 200, contentType: 'application/json',
    body: JSON.stringify({
      projectName, baseDir: '/repo/docs', exists: true, generatedAtUtc: new Date().toISOString(),
      feed: { available: true, reason: null, items: [] },
      inbox: { available: true, reason: null, count: 0, items: [] },
      drift: { available: true, reason: null, overallGrade: 'Empty', areas: [],
        counts: { fresh: 0, aging: 0, stale: 0, graded: 0 } },
      critical: { available: true, reason: null, count: 0, overallGrade: 'none', items: [] },
    }),
  }));
  await page.route(`**/api/projects/${encodedProject}/wiki/grading/status**`, route => route.fulfill({
    status: 200, contentType: 'application/json', body: JSON.stringify({ status: null }),
  }));
  await page.route(`**/api/projects/${encodedProject}/wiki/files/${REL_PATH}`, route => route.fulfill({
    status: 200, contentType: 'application/json', body: JSON.stringify({ relPath: REL_PATH, content: html }),
  }));
  await page.route(`**/api/projects/${encodedProject}/wiki/history/${REL_PATH}`, route => route.fulfill({
    status: 200, contentType: 'application/json',
    body: JSON.stringify({
      relPath: REL_PATH, model: null,
      metadata: { model: null, updatedAt: null, reason: null, taskKey: 'AGT-5177',
        status: null, runCount: null, hasFrontmatter: false },
      commits: [],
    }),
  }));
}

const VARIANTS = [
  { name: 'desktop-light', theme: 'light', viewport: { width: 1920, height: 1080 } },
  { name: 'desktop-dark', theme: 'dark', viewport: { width: 1920, height: 1080 } },
  { name: 'phone-light', theme: 'light', viewport: { width: 390, height: 844 } },
] as const;

for (const variant of VARIANTS) {
  test(`work app reference reaches the chat composer (${variant.name})`, async ({ page, context }, testInfo) => {
    const projects = await api<WatchPath[]>('/api/watch-paths');
    expect(projects.length).toBeGreaterThan(0);
    const projectName = projects[0].name;
    const screenshotDir = process.env.JOB_RESULTS_DIR;
    if (screenshotDir) fs.mkdirSync(screenshotDir, { recursive: true });
    const shot = (name: string): string => screenshotDir
      ? path.join(screenshotDir, `agt-5177-${variant.name}-${name}.png`)
      : testInfo.outputPath(`${name}.png`);
    const errors: string[] = [];
    // Init scripts also run inside the sandboxed frame, where storage and service
    // workers are denied by design; those denials are harness noise, not app errors.
    page.on('pageerror', error => {
      if (!error.message.includes("sandboxed and lacks the 'allow-same-origin' flag")) errors.push(error.message);
    });

    await context.grantPermissions(['clipboard-read', 'clipboard-write']);
    await page.setViewportSize(variant.viewport);
    await page.emulateMedia({ colorScheme: variant.theme });
    await page.addInitScript(theme => { if (window === window.top) localStorage.setItem('atp.studio.theme', theme); }, variant.theme);
    await routeWiki(page, projectName, fs.readFileSync(ARTIFACT_PATH, 'utf8'));

    await page.goto(`/#/projects/${slugFor(projectName)}/wiki`);
    await expect(page.getByTestId('project-wiki-section')).toBeVisible({ timeout: 15_000 });
    await page.getByTestId('project-wiki-filter-toggle').click();
    await page.getByTestId('project-wiki-filter').fill('example-coding-chat');
    await page.getByTestId(`project-wiki-file-${REL_PATH}`).click();

    const frameElement = page.getByTestId('project-wiki-html-frame');
    await expect(frameElement).toBeVisible({ timeout: 10_000 });
    await expect(frameElement).toHaveAttribute('sandbox', 'allow-scripts');
    const app = page.frameLocator('[data-testid="project-wiki-html-frame"]');
    await expect(app.getByRole('heading', { name: 'Coding chat' })).toBeVisible();

    await app.getByRole('tab', { name: 'Decisions' }).click();
    const decision = app.locator('[data-ref="E2"]');
    await decision.getByRole('button', { name: 'Fixed per team member' }).click();
    await expect(decision).toHaveAttribute('aria-pressed', 'true');
    await expect(decision.locator('[data-choice="Fixed per team member"]')).toHaveAttribute('aria-pressed', 'true');
    await app.getByRole('tab', { name: 'Checklist' }).click();
    await app.locator('[data-ref="C2"]').click();
    await app.getByRole('textbox', { name: 'Note' }).fill('X1 first, as decided in E7');
    await expect(app.getByText('2 selected')).toBeVisible();
    await app.getByRole('tab', { name: 'Decisions' }).click();
    await frameElement.screenshot({ path: shot('selected-decision') });

    await app.getByRole('button', { name: 'Copy reference' }).click();

    const composer = page.getByTestId('chat-input');
    await expect(composer).toBeVisible({ timeout: 15_000 });
    await expect(composer).toHaveValue(EXPECTED_REFERENCE);
    expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(EXPECTED_REFERENCE);
    await page.screenshot({ path: shot('reference-in-composer'), fullPage: false });

    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow).toBeLessThanOrEqual(0);
    expect(errors).toEqual([]);
  });
}
