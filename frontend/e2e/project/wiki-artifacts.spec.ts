import { test, expect, type Page } from '@playwright/test';
import * as fs from 'fs';
import * as path from 'path';
import { api } from '../helpers/api';

/**
 * AGT-5178: the Wiki lists the chat artifacts of the project's Studio data repository
 * (AGT-5165) under "Artifacts", filters them by kind, owner and name, opens a version
 * in the sandboxed frame (a work app with its selection bar, AGT-5177), and turns
 * "Take into docs" into a card proposal that becomes a Backlog card on confirmation.
 */
interface WatchPath { name: string }

const FOLDER = 'workspaces/main/projects/demo/artifacts';
const WORK_APP_HTML = fs.readFileSync(
  path.resolve(__dirname, '..', '..', '..', 'docs', 'guides', 'work-apps', 'example-coding-chat.html'), 'utf8');
const ARTIFACTS = [
  {
    name: 'coding-chat', kind: 'app', latestVersion: 2, versionCount: 2, updatedAt: '2026-12-21T09:30:00Z',
    ownerMember: 'product-manager', html: WORK_APP_HTML,
  },
  {
    name: 'pomodoro', kind: 'prototype', latestVersion: 3, versionCount: 3, updatedAt: '2026-12-20T14:05:00Z',
    ownerMember: null,
    html: '<!doctype html><html><head><meta name="studio-artifact-kind" content="prototype"><title>Pomodoro</title></head>'
      + '<body><h1>Pomodoro</h1><p>25:00</p><button type="button">Start</button></body></html>',
  },
  {
    name: 'token-report', kind: 'report', latestVersion: 1, versionCount: 1, updatedAt: '2026-12-19T08:00:00Z',
    ownerMember: 'chief-of-staff',
    html: '<!doctype html><html><head><meta name="studio-artifact-kind" content="report"><title>Token report</title></head>'
      + '<body><h1>Token report</h1><p>1.2 M tokens this week.</p></body></html>',
  },
] as const;

function slugFor(name: string): string {
  return name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
}

function versionsOf(artifact: (typeof ARTIFACTS)[number]) {
  return Array.from({ length: artifact.versionCount }, (_, index) => artifact.latestVersion - index).map(version => ({
    name: artifact.name, version, kind: artifact.kind, ownerMember: artifact.ownerMember, turnId: `turn-${version}`,
    createdAt: artifact.updatedAt, bytes: artifact.html.length, sha256: `sha-${artifact.name}-${version}`,
    path: `${FOLDER}/${artifact.name}/v${version}`,
  }));
}

const GUIDE_PAGE = { name: 'guide.md', title: 'Guide', relPath: 'guide.md', type: 'md', children: [] };

async function routeWiki(page: Page, projectName: string, root: unknown[] = [GUIDE_PAGE]): Promise<unknown[]> {
  const project = encodeURIComponent(projectName);
  await page.route(`**/api/projects/${project}/wiki/tree`, route => route.fulfill({
    status: 200, contentType: 'application/json',
    body: JSON.stringify({
      projectName, baseDir: '/repo/docs', exists: true, root,
    }),
  }));
  await page.route(`**/api/projects/${project}/wiki/pulse**`, route => route.fulfill({
    status: 200, contentType: 'application/json',
    body: JSON.stringify({
      projectName, baseDir: '/repo/docs', exists: true, generatedAtUtc: new Date().toISOString(),
      feed: { available: true, reason: null, items: [] },
      inbox: { available: true, reason: null, count: 0, items: [] },
      drift: { available: true, reason: null, overallGrade: 'Empty', areas: [], counts: { fresh: 0, aging: 0, stale: 0, graded: 0 } },
      critical: { available: true, reason: null, count: 0, overallGrade: 'none', items: [] },
    }),
  }));
  await page.route(`**/api/projects/${project}/wiki/grading/status**`, route => route.fulfill({
    status: 200, contentType: 'application/json', body: JSON.stringify({ status: null }),
  }));
  await page.route(`**/api/projects/${project}/artifacts`, route => route.fulfill({
    status: 200, contentType: 'application/json',
    body: JSON.stringify({ project: projectName, folder: FOLDER, items: ARTIFACTS.map(({ html: _html, ...item }) => item) }),
  }));
  for (const artifact of ARTIFACTS) {
    await page.route(`**/api/projects/${project}/artifacts/${artifact.name}/versions`, route => route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({ project: projectName, name: artifact.name, items: versionsOf(artifact) }),
    }));
    await page.route(`**/api/projects/${project}/artifacts/${artifact.name}/versions/*`, route => route.fulfill({
      status: 200, contentType: 'text/html; charset=utf-8', body: artifact.html,
    }));
  }
  const cards: unknown[] = [];
  await page.route(url => url.pathname.endsWith('/orchestrator-chat/actions'), route => {
    cards.push(route.request().postDataJSON());
    return route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({
        contextKey: `project:${projectName}`,
        proposal: { id: 'directive-1', status: 'executed', kind: 'card.create', resultKey: 'DEMO-42', resultId: 'job-42' },
      }),
    });
  });
  return cards;
}

const VARIANTS = [
  { name: 'desktop-light', theme: 'light', viewport: { width: 1400, height: 900 } },
  { name: 'desktop-dark', theme: 'dark', viewport: { width: 1400, height: 900 } },
  { name: 'phone-light', theme: 'light', viewport: { width: 390, height: 844 } },
  { name: 'phone-dark', theme: 'dark', viewport: { width: 390, height: 844 } },
] as const;

for (const variant of VARIANTS) {
  test(`wiki lists, filters, opens and proposes chat artifacts (${variant.name})`, async ({ page }, testInfo) => {
    const projects = await api<WatchPath[]>('/api/watch-paths');
    expect(projects.length).toBeGreaterThan(0);
    const projectName = projects[0].name;
    const screenshotDir = process.env.JOB_RESULTS_DIR;
    if (screenshotDir) fs.mkdirSync(screenshotDir, { recursive: true });
    const shot = (name: string): string => screenshotDir
      ? path.join(screenshotDir, `agt-5178-${variant.name}-${name}.png`)
      : testInfo.outputPath(`${name}.png`);
    const errors: string[] = [];
    // Init scripts also run inside the sandboxed frame, where storage is denied by design.
    page.on('pageerror', error => {
      if (!error.message.includes("sandboxed and lacks the 'allow-same-origin' flag")) errors.push(error.message);
    });

    await page.setViewportSize(variant.viewport);
    await page.emulateMedia({ colorScheme: variant.theme });
    await page.addInitScript(theme => { if (window === window.top) localStorage.setItem('atp.studio.theme', theme); }, variant.theme);
    const cards = await routeWiki(page, projectName);

    await page.goto(`/#/projects/${slugFor(projectName)}/wiki`);
    await expect(page.getByTestId('project-wiki-section')).toBeVisible({ timeout: 15_000 });
    await page.getByTestId('project-wiki-artifacts-node').click();

    const pane = page.getByTestId('wiki-artifacts');
    const rows = pane.locator('[data-testid^="wiki-artifact-row-"]');
    await expect(rows).toHaveCount(3);
    for (const [name, kind, owner, version] of [
      ['pomodoro', 'Prototype', 'Orchestrator', 'v3'],
      ['coding-chat', 'Work app', 'product-manager', 'v2'],
      ['token-report', 'Report', 'chief-of-staff', 'v1'],
    ]) {
      const row = pane.getByTestId(`wiki-artifact-row-${name}`);
      await expect(row.getByTestId('wiki-artifact-kind')).toHaveText(kind);
      await expect(row.getByTestId('wiki-artifact-owner')).toHaveText(owner);
      await expect(row.getByTestId('wiki-artifact-version')).toHaveText(version);
      await expect(row.getByTestId('wiki-artifact-date')).toHaveAttribute('datetime', /^2026-12-/);
    }
    await page.screenshot({ path: shot('list') });

    await pane.getByTestId('wiki-artifacts-kind-report').click();
    await expect(rows).toHaveCount(1);
    await expect(pane.getByTestId('wiki-artifact-row-token-report')).toBeVisible();
    await pane.getByTestId('wiki-artifacts-kind-all').click();
    await pane.getByTestId('wiki-artifacts-owner').selectOption({ label: 'Orchestrator' });
    await expect(rows).toHaveCount(1);
    await expect(pane.getByTestId('wiki-artifact-row-pomodoro')).toBeVisible();
    await pane.getByTestId('wiki-artifacts-owner').selectOption({ label: 'All owners' });
    await pane.getByTestId('wiki-artifacts-search').fill('chat');
    await expect(rows).toHaveCount(1);
    await expect(pane.getByTestId('wiki-artifact-row-coding-chat')).toBeVisible();
    await pane.getByTestId('wiki-artifacts-search').fill('');
    await expect(rows).toHaveCount(3);

    await pane.getByTestId('wiki-artifact-row-pomodoro').click();
    const frame = pane.getByTestId('wiki-artifact-frame');
    await expect(frame).toHaveAttribute('sandbox', 'allow-scripts');
    await expect(page.frameLocator('[data-testid="wiki-artifact-frame"]').getByRole('heading', { name: 'Pomodoro' })).toBeVisible();

    await pane.getByTestId('wiki-artifact-row-coding-chat').click();
    const app = page.frameLocator('[data-testid="wiki-artifact-frame"]');
    await expect(app.getByRole('heading', { name: 'Coding chat' })).toBeVisible({ timeout: 10_000 });
    await expect(frame).toHaveAttribute('srcdoc', new RegExp(`data-work-app-path="${FOLDER}/coding-chat/v2/index.html"`));
    await app.getByRole('tab', { name: 'Decisions' }).click();
    await app.locator('[data-ref="E2"]').getByRole('button', { name: 'Fixed per team member' }).click();
    await expect(app.getByText('1 selected')).toBeVisible();
    await expect(app.getByRole('button', { name: 'Copy reference' })).toBeVisible();
    await page.screenshot({ path: shot('work-app') });

    await pane.getByTestId('wiki-artifact-take-into-docs').click();
    const proposal = pane.getByTestId('wiki-artifact-proposal');
    await expect(proposal.getByTestId('wiki-artifact-proposal-path')).toHaveText(`${FOLDER}/coding-chat/v2/index.html`);
    await expect(proposal.getByTestId('wiki-artifact-proposal-version')).toHaveText('v2');
    await expect(proposal.getByTestId('wiki-artifact-proposal-folder')).toHaveValue('docs/work-apps/');
    expect(cards).toEqual([]);
    await proposal.getByTestId('wiki-artifact-proposal-create').click();
    await expect(proposal.getByTestId('wiki-artifact-proposal-result')).toContainText('Card DEMO-42 created in Backlog');
    expect(cards).toHaveLength(1);
    const card = cards[0] as { kind: string; args: { title: string; lane: string; prompt: string } };
    expect(card.kind).toBe('card.create');
    expect(card.args.title).toBe('Take coding-chat v2 into docs');
    expect(card.args.lane).toBe('0-backlog');
    expect(card.args.prompt).toContain(`Artifact path: ${FOLDER}/coding-chat/v2/index.html`);
    expect(card.args.prompt).toContain('Version: v2');
    await proposal.scrollIntoViewIfNeeded();
    await page.screenshot({ path: shot('proposal-created') });

    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow).toBeLessThanOrEqual(0);
    expect(errors).toEqual([]);
  });
}

/** AGT-5441: a project without any Wiki page still reaches its artifacts. */
for (const variant of [
  { name: '1440x900-light', theme: 'light', viewport: { width: 1440, height: 900 } },
  { name: '1440x900-dark', theme: 'dark', viewport: { width: 1440, height: 900 } },
  { name: '390x844-light', theme: 'light', viewport: { width: 390, height: 844 } },
] as const) {
  test(`wiki without pages opens the artifacts (${variant.name})`, async ({ page }, testInfo) => {
    const [{ name: projectName }] = await api<WatchPath[]>('/api/watch-paths');
    const screenshotDir = process.env.JOB_RESULTS_DIR;
    if (screenshotDir) fs.mkdirSync(screenshotDir, { recursive: true });
    const shot = (name: string): string => screenshotDir
      ? path.join(screenshotDir, `agt-5441-${variant.name}-${name}.png`)
      : testInfo.outputPath(`${name}.png`);
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));

    await page.setViewportSize(variant.viewport);
    await page.emulateMedia({ colorScheme: variant.theme });
    await page.addInitScript(theme => localStorage.setItem('atp.studio.theme', theme), variant.theme);
    await routeWiki(page, projectName, []);

    await page.goto(`/#/projects/${slugFor(projectName)}/wiki`);
    await expect(page.getByTestId('project-wiki-no-pages')).toHaveText('No pages under /repo/docs yet.', { timeout: 15_000 });
    await expect(page.getByTestId('project-wiki-nav-empty')).toBeVisible();
    await expect(page.getByTestId('project-wiki-overview-node')).toHaveCount(0);
    if (variant.viewport.width < 880) {
      const nav = (await page.getByTestId('project-wiki-tree').boundingBox())!;
      const notice = (await page.getByTestId('project-wiki-no-pages').boundingBox())!;
      expect(notice.y - (nav.y + nav.height), 'the viewer follows the short navigation without a gap').toBeLessThan(4);
    }
    await page.screenshot({ path: shot('no-pages') });

    await page.getByTestId('project-wiki-artifacts-node').click();
    await expect(page.locator('[data-testid^="wiki-artifact-row-"]')).toHaveCount(ARTIFACTS.length);
    await expect(page.getByTestId('wiki-artifact-row-pomodoro')).toBeVisible();
    await page.screenshot({ path: shot('artifacts') });

    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow).toBeLessThanOrEqual(0);
    expect(errors).toEqual([]);
  });
}
