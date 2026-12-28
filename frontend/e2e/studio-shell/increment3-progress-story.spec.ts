import { expect, test, type APIRequestContext, type Page, type Route } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { createReadStream, existsSync, mkdirSync, readFileSync } from 'node:fs';
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { extname, resolve, sep } from 'node:path';
import { setTheme, type Theme } from '../helpers/theme';
import type { Milestone, MilestoneFilter } from '../../src/app/features/progress-story/models/milestone';
import {
  FIXTURE_CALLER, FIXTURE_PROJECT, fixtureMilestoneList, fixtureMilestones,
} from '../../src/app/features/progress-story/testing/milestone-fixtures';

/**
 * AGT-5026: Progress & Story in the Work group on the isolated demo stack
 * (`npm run e2e` selects the demo profile for studio-shell/increment3-*).
 *
 * The routed tests answer the milestone API from fixtures shaped like
 * AGT-5024's list (four milestones over three days, code by area, top files,
 * views with and without a route), so every number is known. One test drives
 * the real milestone API of the demo backend: it proposes and confirms
 * milestones on the demo project's repository and checks that seen and course
 * corrections leave the state alone. The views are captured in both themes at
 * 1440 and 390 px beside the Increment 2 prototype view (`#progress`).
 */
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5026'), 'progress-story');
const DESIGN = resolve(__dirname, '..', '..', '..', 'docs', 'design');
const REFERENCE = resolve(DESIGN, 'reference');
const MILESTONES_PATH = `/api/projects/${encodeURIComponent(FIXTURE_PROJECT)}/milestones`;
const PROJECT_SLUG = 'demo-app';
/** Fixture screenshots are Increment 3 reference images. */
const SHOTS: Readonly<Record<string, string>> = {
  'board-before': 'projects-light.png', 'board-after': 'overview-light.png',
  'concept-before': 'decisions-light.png', 'concept-after': 'documents-light.png',
  'operations-before': 'installation-light.png', 'operations-after': 'operations-light.png',
};

const WIDTHS = [1440, 390] as const;
const THEMES: readonly Theme[] = ['light', 'dark'];

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(300_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
});

/**
 * Serve docs/design for the Increment 2 prototype. It loads the Increment 0
 * stylesheet and scripts from `../prototype/`, which docs/design does not
 * carry (docs/design/README.md), so the stylesheet comes from Increment 3 and
 * the scripts are empty; the `#progress` view needs neither.
 */
async function servePrototypes(): Promise<{ server: Server; base: string }> {
  const types: Record<string, string> = { '.html': 'text/html', '.css': 'text/css', '.js': 'text/javascript', '.png': 'image/png' };
  const server = createServer((request, response) => {
    let path = decodeURIComponent(new URL(request.url ?? '/', 'http://localhost').pathname);
    if (path === '/prototype/styles.css') path = '/prototype-inc3/styles.css';
    else if (path.startsWith('/prototype/')) { response.writeHead(200, { 'content-type': 'text/javascript' }); response.end(''); return; }
    const file = resolve(DESIGN, `.${path}`);
    if (!file.startsWith(DESIGN + sep) || !existsSync(file)) { response.writeHead(404); response.end(); return; }
    response.writeHead(200, { 'content-type': types[extname(file)] ?? 'application/octet-stream' });
    createReadStream(file).pipe(response);
  });
  await new Promise<void>(done => server.listen(0, '127.0.0.1', done));
  return { server, base: `http://127.0.0.1:${(server.address() as AddressInfo).port}` };
}

interface FixtureApi { readonly requests: string[]; milestones: Milestone[]; }

/** Answer the milestone API of the demo project from fixtures, the way AGT-5024 answers it. */
async function routeMilestones(page: Page): Promise<FixtureApi> {
  const api: FixtureApi = { requests: [], milestones: fixtureMilestones() };
  await page.route('**/fixture-shots/*.png', route => route.fulfill({
    contentType: 'image/png',
    body: readFileSync(resolve(REFERENCE, SHOTS[new URL(route.request().url()).pathname.split('/').pop()!.replace('.png', '')] ?? 'overview-light.png')),
  }));
  await page.route(url => url.pathname.startsWith(MILESTONES_PATH), async (route: Route) => {
    const request = route.request();
    const url = new URL(request.url());
    api.requests.push(`${request.method()} ${url.pathname}${url.search}`);
    const rest = url.pathname.slice(MILESTONES_PATH.length).split('/').filter(Boolean);
    if (request.method() === 'GET' && rest.length === 0) {
      const filter = (url.searchParams.get('filter') ?? 'all') as MilestoneFilter;
      return route.fulfill({ json: fixtureMilestoneList(api.milestones, filter) });
    }
    const [id, action] = rest;
    const index = api.milestones.findIndex(milestone => milestone.id === id);
    if (request.method() !== 'POST' || index < 0) return route.fulfill({ status: 404, json: { error: 'milestone-not-found' } });
    const milestone = api.milestones[index];
    if (action === 'seen') {
      if (!milestone.seenBy.includes(FIXTURE_CALLER)) milestone.seenBy = [...milestone.seenBy, FIXTURE_CALLER];
      return route.fulfill({ json: milestone });
    }
    if (action === 'course-corrections') {
      const text = String((request.postDataJSON() as { text?: string }).text ?? '');
      const next = milestone.courseCorrections.length + 1;
      milestone.courseCorrections = [...milestone.courseCorrections, {
        id: `CC-${next}`, text, author: FIXTURE_CALLER, at: new Date().toISOString(), state: 'open', decisionRecordKey: `DEC-DEMO-9${next}`,
      }];
      return route.fulfill({ status: 201, json: milestone });
    }
    return route.fulfill({ status: 404, json: { error: 'not-found' } });
  });
  return api;
}

async function openProgress(page: Page, hash = `#/progress/${PROJECT_SLUG}`): Promise<void> {
  await page.goto(`/${hash}`);
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('progress-story')).toBeVisible({ timeout: 30_000 });
}

const card = (page: Page, id: string) => page.locator(`[data-testid="milestone-card"][data-milestone="${id}"]`);
const numberIn = async (page: Page, testId: string) => Number((await page.getByTestId(testId).first().innerText()).replace(/[^0-9]/g, ''));

test('Progress & Story sits in the Work group with the unread badge and shows the digest of the fixture milestones', async ({ page }) => {
  const api = await routeMilestones(page);
  await page.goto('/#/board');
  await expect(page.getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
  const work = page.getByTestId('studio-nav-group-work');
  await expect(work.locator('.studio-nav__label')).toHaveText(['Overview', 'Journal', 'Taskboard', 'Projects', 'Decisions', 'Progress & Story', 'Benchmark', 'Chat']);
  await page.getByTestId('studio-nav-progress').click();
  await expect(page.getByTestId('progress-story')).toBeVisible();
  await expect(page.getByTestId('studio-nav-progress')).toHaveAttribute('aria-current', 'page');
  // AGT-5116: with All projects the item shows the digest of the header workspace.
  await expect.poll(() => new URL(page.url()).hash).toBe('#/progress');
  await expect(page.getByTestId('progress-story')).toHaveAttribute('data-workspace', 'true');

  // The bare route stays workspace-wide; the Project filter switches to one project.
  await page.goto('/#/progress');
  await expect(page.getByTestId('progress-story')).toHaveAttribute('data-workspace', 'true', { timeout: 30_000 });
  await page.getByTestId('progress-project-filter').selectOption(FIXTURE_PROJECT);
  await expect(page.getByTestId('progress-story')).toHaveAttribute('data-project', FIXTURE_PROJECT);
  await expect.poll(() => new URL(page.url()).hash).toBe(`#/progress/${PROJECT_SLUG}`);

  await openProgress(page);
  await expect(page.getByTestId('progress-story')).toHaveAttribute('data-project', FIXTURE_PROJECT);
  await expect(page.getByTestId('studio-nav-count-progress')).toHaveText('2');

  // Header: the API summary.
  await expect(page.getByTestId('progress-summary-unread')).toHaveText('2');
  await expect(page.getByTestId('progress-summary-corrections')).toHaveText('1');
  await expect(page.getByTestId('progress-summary-autonomy')).toHaveText('60%');
  await expect(page.getByTestId('progress-area')).toHaveCount(6);
  const added = (await page.getByTestId('progress-area-added').allInnerTexts()).map(value => Number(value.replace(/[^0-9]/g, '')));
  await expect(page.getByTestId('progress-areas-total')).toContainText(`+${added.reduce((sum, value) => sum + value, 0).toLocaleString('en-US')}`);

  // Day chapters, newest first, with the day numbers; milestones newest first.
  const days = page.getByTestId('progress-day');
  await expect(days).toHaveCount(3);
  expect(await days.evaluateAll(nodes => nodes.map(node => node.getAttribute('data-date')))).toEqual(['2026-12-13', '2026-12-12', '2026-12-10']);
  expect(await page.getByTestId('milestone-card').evaluateAll(nodes => nodes.map(node => node.getAttribute('data-milestone'))))
    .toEqual(['MS-4', 'MS-3', 'MS-2', 'MS-1']);
  const today = days.first();
  await expect(today.getByTestId('progress-day-count')).toHaveText('2 milestones');
  await expect(today.getByTestId('progress-day-lines')).toHaveText('+2,920 / −295 lines');
  await expect(today.getByTestId('progress-day-views')).toHaveText('2 views changed');
  await expect(today.getByTestId('progress-day-usage')).toContainText('812k tok · $5.48 · 2 models');

  // A confirmed card: story, pitch, decision links, before shot, numbers, usage.
  const confirmed = card(page, 'MS-4');
  await expect(confirmed.getByTestId('milestone-story')).toContainText('never turn red');
  await expect(confirmed.getByTestId('milestone-pitch')).toContainText('released DEC-DEMO-55');
  await expect(confirmed.getByTestId('milestone-decision').first()).toHaveAttribute('href', '#/decisions/DEC-DEMO-58');
  await expect(confirmed.getByTestId('milestone-decided-by')).toContainText('Chief of staff (team member)');
  await expect(confirmed.getByTestId('milestone-second-opinion')).toContainText('Quality lead: Agreed');
  await expect(confirmed.getByTestId('milestone-before').locator('img')).toHaveJSProperty('complete', true);
  await expect(confirmed.getByTestId('milestone-views-changed')).toHaveText('2');
  await expect(confirmed.getByTestId('milestone-lines')).toHaveText('+1,940 / −185');
  await expect(confirmed.getByTestId('milestone-test-lines')).toHaveText('+410 / −12 in 3 files');
  await expect(confirmed.getByTestId('milestone-top-file')).toHaveCount(4);
  await expect(confirmed.getByTestId('milestone-usage')).toHaveText('346k tok · $2.38');

  // Proposed and confirmed milestones look different.
  const proposed = card(page, 'MS-3');
  await expect(proposed).toHaveAttribute('data-state', 'proposed');
  await expect(proposed.getByTestId('milestone-waiting')).toHaveText('Proposed by Chronicler · waits for the team lead to confirm it');
  const border = async (id: string) => card(page, id).evaluate(node => getComputedStyle(node).borderTopStyle);
  expect(await border('MS-3')).toBe('dashed');
  expect(await border('MS-4')).toBe('solid');

  // Live after: the Studio itself in a frame; a view without a route shows the after screenshot.
  await confirmed.getByTestId('milestone-live-after').click();
  const frame = confirmed.getByTestId('milestone-live-frame');
  await expect(frame).toBeVisible();
  const src = new URL((await frame.getAttribute('src'))!);
  expect(src.origin).toBe(new URL(page.url()).origin);
  expect(src.hash).toBe('#/board');
  await expect(confirmed.frameLocator('[data-testid="milestone-live-frame"]').getByTestId('studio-titlebar')).toBeVisible({ timeout: 30_000 });
  await confirmed.getByTestId('milestone-view-select').selectOption({ label: 'concept-review' });
  await expect(confirmed.getByTestId('milestone-live-after')).toHaveCount(0);
  await expect(confirmed.getByTestId('milestone-after-shot')).toHaveAttribute('src', '/fixture-shots/concept-after.png');
  expect(api.requests.some(entry => entry.startsWith('GET') && !entry.includes('filter='))).toBe(true);
});

test('the filters change the list through the API filter', async ({ page }) => {
  const api = await routeMilestones(page);
  await openProgress(page);
  const expected: Record<string, string[]> = {
    autonomous: ['MS-4', 'MS-2'], ui: ['MS-4'], ops: ['MS-2'], unread: ['MS-4', 'MS-3'], all: ['MS-4', 'MS-3', 'MS-2', 'MS-1'],
  };
  for (const [filter, ids] of Object.entries(expected)) {
    await page.getByTestId(`progress-filter-${filter}`).click();
    await expect(page.getByTestId('progress-story')).toHaveAttribute('data-filter', filter);
    await expect.poll(() => page.getByTestId('milestone-card').evaluateAll(nodes => nodes.map(node => node.getAttribute('data-milestone'))))
      .toEqual(ids);
    if (filter !== 'all') expect(api.requests).toContain(`GET ${MILESTONES_PATH}?filter=${filter}`);
    // The header counts cover the whole project under every filter.
    await expect(page.getByTestId('progress-summary-unread')).toHaveText('2');
  }
});

test('mark as seen lowers the unread count and a course correction shows as open; neither changes the state', async ({ page }) => {
  const api = await routeMilestones(page);
  await openProgress(page);
  await card(page, 'MS-4').getByTestId('milestone-mark-seen').click();
  await expect(page.getByTestId('progress-summary-unread')).toHaveText('1');
  await expect(page.getByTestId('studio-nav-count-progress')).toHaveText('1');
  await expect(card(page, 'MS-4').getByTestId('milestone-mark-seen')).toHaveText('Seen');
  await expect(card(page, 'MS-4')).toHaveAttribute('data-state', 'confirmed');

  const proposed = card(page, 'MS-3');
  await proposed.getByTestId('milestone-course-correction').click();
  await proposed.getByTestId('milestone-correction-text').fill('Keep the old chat header for now.');
  await proposed.getByTestId('milestone-correction-send').click();
  await expect(proposed.getByTestId('milestone-correction')).toContainText('Keep the old chat header for now.');
  await expect(proposed.getByTestId('milestone-correction-state')).toContainText('Open');
  await expect(proposed).toHaveAttribute('data-state', 'proposed');
  await expect(page.getByTestId('progress-summary-corrections')).toHaveText('2');
  expect(api.requests).toContain(`POST ${MILESTONES_PATH}/MS-4/seen`);
  expect(api.requests).toContain(`POST ${MILESTONES_PATH}/MS-3/course-corrections`);
  expect(api.milestones.map(milestone => milestone.state)).toEqual(['confirmed', 'proposed', 'confirmed', 'confirmed']);
});

test('the real milestone API of the demo backend fills the digest', async ({ page, request }) => {
  const commit = execFileSync('git', ['-C', resolve(process.env['PW_E2E_WORKSPACE']!, 'projects', PROJECT_SLUG), 'rev-parse', 'HEAD'],
    { encoding: 'utf8' }).trim();
  const run = Date.now().toString(36);
  // Mutations need a registered client: the Chronicler and the team lead act through their own identity.
  const registration = await request.post('/api/clients/register', { data: { displayName: `playwright-progress-${run}` } });
  expect(registration.ok(), await registration.text()).toBe(true);
  const headers = { 'X-Client-Id': (await registration.json() as { id: string }).id };
  const confirmedId = await propose(request, headers, { name: `Confirmed e2e milestone ${run}`, sourceRef: `e2e-${run}-1`, commit, category: 'ui' });
  const decided = await request.post(`${MILESTONES_PATH}/${confirmedId}/confirm`, { headers, data: { reason: 'The release shipped the export view.' } });
  expect(decided.status(), await decided.text()).toBe(200);
  const proposedId = await propose(request, headers, { name: `Proposed e2e milestone ${run}`, sourceRef: `e2e-${run}-2`, commit, category: 'ops' });

  await openProgress(page);
  const confirmedCard = card(page, confirmedId);
  const proposedCard = card(page, proposedId);
  await expect(confirmedCard).toHaveAttribute('data-state', 'confirmed');
  await expect(confirmedCard.getByTestId('milestone-pitch')).toContainText('The release shipped the export view.');
  await expect(proposedCard).toHaveAttribute('data-state', 'proposed');
  await expect(proposedCard.getByTestId('milestone-waiting')).toContainText('waits for the team lead');
  const ids = await page.getByTestId('milestone-card').evaluateAll(nodes => nodes.map(node => node.getAttribute('data-milestone')));
  expect(ids.indexOf(proposedId)).toBeLessThan(ids.indexOf(confirmedId));

  const unread = await numberIn(page, 'progress-summary-unread');
  expect(unread).toBeGreaterThanOrEqual(2);
  await proposedCard.getByTestId('milestone-mark-seen').click();
  await expect(page.getByTestId('progress-summary-unread')).toHaveText(String(unread - 1));
  await proposedCard.getByTestId('milestone-course-correction').click();
  await proposedCard.getByTestId('milestone-correction-text').fill('Name the export formats in the story.');
  await proposedCard.getByTestId('milestone-correction-send').click();
  await expect(proposedCard.getByTestId('milestone-correction')).toContainText('Name the export formats in the story.');
  await expect(proposedCard.getByTestId('milestone-correction-state')).toContainText('Open');

  const list = await (await request.get(MILESTONES_PATH)).json() as { milestones: Milestone[] };
  const stored = list.milestones.find(milestone => milestone.id === proposedId)!;
  expect(stored.state).toBe('proposed');
  expect(stored.seenBy.length).toBe(1);
  expect(stored.courseCorrections.map(correction => correction.state)).toEqual(['open']);
});

async function propose(request: APIRequestContext, headers: Record<string, string>,
  body: { name: string; sourceRef: string; commit: string; category: string }): Promise<string> {
  const response = await request.post(MILESTONES_PATH, {
    headers,
    data: { ...body, sourceKind: 'release', story: 'Written by the Progress & Story e2e spec.', proposedBy: 'Chronicler' },
  });
  expect(response.status(), await response.text()).toBe(201);
  return (await response.json() as Milestone).id;
}

for (const theme of THEMES) {
  for (const width of WIDTHS) {
    test(`captures Progress & Story in ${theme} at ${width} px beside the prototype`, async ({ page }) => {
      const height = width === 390 ? 844 : 900;
      await page.setViewportSize({ width, height });
      await routeMilestones(page);
      await openProgress(page);
      await setTheme(page, theme);
      await expect(page.getByTestId('milestone-card')).toHaveCount(4);
      await page.evaluate(() => document.fonts.ready);
      await page.waitForTimeout(400);
      await page.screenshot({ path: resolve(RESULTS, `progress-story-${theme}-${width}.png`) });
      // The shell scrolls inside its main column, so a tall viewport shows the whole digest.
      await page.setViewportSize({ width, height: width === 390 ? 7200 : 4400 });
      await page.waitForTimeout(400);
      await page.screenshot({ path: resolve(RESULTS, `progress-story-full-${theme}-${width}.png`) });
      await page.setViewportSize({ width, height });
      await card(page, 'MS-4').scrollIntoViewIfNeeded();
      await card(page, 'MS-4').getByTestId('milestone-live-after').click();
      await expect(card(page, 'MS-4').getByTestId('milestone-live-frame')).toBeVisible();
      await page.waitForTimeout(1500);
      await card(page, 'MS-4').screenshot({ path: resolve(RESULTS, `progress-story-live-after-${theme}-${width}.png`) });

      const { server, base } = await servePrototypes();
      try {
        const prototype = await page.context().newPage();
        await prototype.setViewportSize({ width, height });
        await prototype.goto(`${base}/prototype-inc2/index.html#progress`);
        await prototype.evaluate(t => document.documentElement.setAttribute('data-theme', t), theme);
        await expect(prototype.getByRole('heading', { name: 'Progress & Story', level: 1 })).toBeVisible();
        await prototype.waitForTimeout(300);
        await prototype.screenshot({ path: resolve(RESULTS, `prototype-progress-${theme}-${width}.png`), fullPage: width === 1440 });
        await prototype.close();
      } finally {
        server.close();
      }
    });
  }
}
