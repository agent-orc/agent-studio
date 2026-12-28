import { expect, test, type FrameLocator, type Locator, type Page } from '@playwright/test';
import { PHONES, boardTraffic, emptyCopy, expectNoHorizontalOverflow, json, load, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';
import {
  BRIEF, NOTES_DOCUMENT, NOTES_ID, NOTES_TITLE, PROJECT, RELEASE_LIST, RELEASE_PAGE, REPORTS, SERVERS_ID, SERVERS_TITLE, TEAM,
  daysAgo, serversDocument,
} from './fixtures/reading-fixtures';

/**
 * AGT-5396: the Read page of the phone view. The list with search and
 * "Continue reading", and one document with its short version, the full text
 * in the isolated frame, the contents, the text size and the questions inside.
 * The backend is fully mocked. Screenshots of every state at 390x844 in light
 * and dark go to `JOB_RESULTS_DIR/mobile-read/`.
 */

const capture = phoneCapture('mobile-read');
const SERVERS = `/#/m/read/${PROJECT.id}/${SERVERS_ID}`;
const NOTES = `/#/m/read/${PROJECT.id}/${NOTES_ID}`;

interface Backend {
  requests: string[];
  errors: string[];
  prepared: Record<string, unknown>[];
}

async function mockReading(page: Page): Promise<Backend> {
  const boot = await mockBackend(page);
  const prepared: Record<string, unknown>[] = [];
  let recorded: unknown[] = [];
  const documents = `**/api/projects/${encodeURIComponent(PROJECT.name)}/workbenches`;
  await page.route(/\/api\/workbenches\?view=brief$/, route => json(route, BRIEF));
  await page.route(`${documents}/*`, route => route.fulfill({ status: 404, contentType: 'application/json', body: '{}' }));
  await page.route(`${documents}/${SERVERS_ID}`, route => json(route, serversDocument(recorded, recorded.length ? daysAgo(0) : undefined)));
  await page.route(`${documents}/${NOTES_ID}`, route => json(route, NOTES_DOCUMENT));
  for (const step of ['prepare', 'confirm']) {
    await page.route(`${documents}/${SERVERS_ID}/decisions/${step}`, route => {
      const body = route.request().postDataJSON() as Record<string, unknown>;
      if (step === 'prepare') prepared.push(body);
      else recorded = prepared[prepared.length - 1]['responses'] as unknown[];
      return json(route, {
        success: true, errorCode: null, error: null, workbenchId: SERVERS_ID, operationId: body['operationId'], outcome: 'record-only',
        decisionStage: step === 'prepare' ? 'prepared' : 'succeeded', revision: `revision-${step}`, fingerprint: `fingerprint-${step}`,
        spawnedTaskKeys: [], responses: prepared[prepared.length - 1]['responses'], idempotent: false,
      });
    });
  }
  await page.route('**/api/projects/*/deploy/release-pages', route => json(route, RELEASE_LIST));
  await page.route('**/api/projects/*/deploy/release-pages/v2.4.0', route => json(route, RELEASE_PAGE));
  await page.route(/\/api\/workspaces$/, route => json(route, [{ id: 'ws-default' }]));
  await page.route('**/api/workspaces/ws-default/team-members', route => json(route, TEAM));
  await page.route('**/api/workspaces/ws-default/team-members/reports', route => json(route, REPORTS));
  return { ...boot, prepared };
}

/** Playwright's own `serviceWorkers: 'block'` script throws inside every sandboxed frame; that is not an error of the page. */
function pageErrors(backend: Backend): string[] {
  return backend.errors.filter(error => !error.includes("Failed to read the 'serviceWorker' property"));
}

function fullText(page: Page): FrameLocator {
  return page.frameLocator('[data-testid="read-document"] iframe');
}

function rows(page: Page, section: string): Locator {
  return page.getByTestId(`read-section-${section}`).getByTestId('read-row').locator('h3');
}

async function openSegment(page: Page, segment: 'short' | 'full' | 'contents'): Promise<void> {
  await page.getByTestId(`read-segment-${segment}`).tap();
}

/** The frame itself must not scroll sideways, and wide content must scroll inside its own box. */
async function expectFrameFits(frame: FrameLocator, label: string): Promise<void> {
  const sizes = await frame.locator('html').evaluate(root => {
    const scrolls = (selector: string) => {
      const box = document.querySelector(selector)?.closest('[data-studio-reading-scroll]');
      return !!box && box.scrollWidth > box.clientWidth + 20;
    };
    window.scrollTo(200, window.scrollY);
    return { wider: root.scrollWidth - root.clientWidth, sideways: window.scrollX, table: scrolls('table'), picture: scrolls('img') };
  });
  expect(sizes, label).toEqual({ wider: 0, sideways: 0, table: true, picture: true });
}

for (const phone of PHONES) {
  test.describe(`Read at ${phone.width}x${phone.height}`, () => {
    test.use({ viewport: phone, hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

    test('lists questions, new documents and the rest by kind, and finds history only by search', async ({ page }) => {
      const backend = await mockReading(page);
      await page.goto('/#/m/read');
      await expect(rows(page, 'questions')).toHaveText([SERVERS_TITLE]);
      await expect(rows(page, 'new')).toHaveText([
        'Reading the quota early enough', 'Report from Quality', 'What changed in version 2.4.0', NOTES_TITLE,
      ]);
      await expect(rows(page, 'concept')).toHaveCount(3);
      await expect(rows(page, 'plan')).toHaveText(['Plan for the phone view']);
      await expect(page.getByText(/new documents? since yesterday\./)).toBeVisible();
      await expect(page.getByText('Hosting before the move')).toHaveCount(0);
      await expect(page.getByTestId('read-continue')).toHaveCount(0);
      const text = await page.getByTestId('mobile-page-read').innerText();
      expect(text, 'no keys, hashes or Markdown marks').not.toMatch(/AGT-|\*\*|`|#|[0-9a-f]{12}/);
      await expectNoHorizontalOverflow(page, 'list');
      for (const row of await page.getByTestId('read-row').all())
        expect((await row.boundingBox())!.height, 'a row is a 48 px touch target').toBeGreaterThanOrEqual(48);

      await page.getByTestId('read-search').fill('hosting');
      await expect(page.getByTestId('read-results').getByTestId('read-row').locator('h3')).toHaveText(['Hosting before the move']);
      await page.getByTestId('read-search').fill('active server never');
      await expect(page.getByText('No document has these words in its title or its first sentence.')).toBeVisible();
      await page.getByTestId('read-search').fill('update never');
      await expect(page.getByTestId('read-results').locator('h3')).toHaveText([SERVERS_TITLE]);
      await page.getByTestId('read-results').getByTestId('read-row').tap();
      await expect(page).toHaveURL(new RegExp(`${SERVERS.slice(1)}$`));
      await page.getByTestId('mobile-page-back').tap();
      await expect(page).toHaveURL(/#\/m\/read$/);
      expect(boardTraffic(backend)).toEqual([]);
      expect(pageErrors(backend)).toEqual([]);
    });

    test('shows an HTML document without sideways scrolling and continues it after a reload', async ({ page }) => {
      const backend = await mockReading(page);
      await load(page, SERVERS);
      await expect(page.getByTestId('mobile-page-title')).toHaveText(SERVERS_TITLE);
      await expect(page.getByTestId('read-minutes')).toHaveText('8 minutes left');
      await expect(page.getByTestId('read-short')).not.toContainText('**');
      await expectNoHorizontalOverflow(page, 'short');

      await openSegment(page, 'full');
      const frame = fullText(page);
      await expect(frame.locator('h1')).toBeVisible();
      await expect(frame.locator('[data-studio-reading-scroll] table')).toHaveCount(1);
      await expectNoHorizontalOverflow(page, 'full');
      await expectFrameFits(frame, 'the full text');
      const sandbox = await page.locator('[data-testid="read-document"] iframe').getAttribute('sandbox');
      expect(sandbox, 'the frame stays isolated').not.toContain('allow-same-origin');
      expect(await frame.locator('p').first().evaluate(text => [getComputedStyle(text).fontSize, text.getBoundingClientRect().left]))
        .toEqual(['17px', 16]);

      const reached = await frame.locator('html').evaluate(root => {
        window.scrollTo(0, (root.scrollHeight - window.innerHeight) / 2);
        return window.scrollY;
      });
      await expect(page.getByTestId('read-progress')).toHaveAttribute('aria-valuenow', /^(49|50|51)$/);
      await expect(page.getByTestId('read-minutes')).toHaveText(/^[45] minutes left$/);
      await page.reload();
      await expect.poll(() => fullText(page).locator('html').evaluate(() => window.scrollY)).toBeGreaterThan(reached - 40);
      await expect(page.getByTestId('read-progress')).toHaveAttribute('aria-valuenow', /^(49|50|51)$/);

      await page.getByTestId('mobile-page-back').tap();
      const card = page.getByTestId('read-continue');
      await expect(card).toContainText(SERVERS_TITLE);
      await expect(card).toContainText(/[45] minutes left · 2 questions inside/);
      await page.reload();
      await expect(card).toBeVisible();
      await card.tap();
      await expect(page.getByTestId('read-segment-full')).toHaveAttribute('aria-pressed', 'true');
      await expect.poll(() => fullText(page).locator('html').evaluate(() => window.scrollY)).toBeGreaterThan(reached - 40);

      // Read to the end: the document no longer waits in "Continue reading".
      await fullText(page).locator('html').evaluate(root => window.scrollTo(0, root.scrollHeight));
      await expect(page.getByTestId('read-minutes')).toHaveText('Read');
      await page.getByTestId('mobile-page-back').tap();
      await expect(card).toHaveCount(0);
      await expect(page.getByTestId('read-section-questions')).toContainText('· Read');
      expect(boardTraffic(backend)).toEqual([]);
      expect(pageErrors(backend)).toEqual([]);
    });

    test('changes the text size and keeps the place and the choice', async ({ page }) => {
      const backend = await mockReading(page);
      await load(page, SERVERS);
      await openSegment(page, 'full');
      const paragraph = fullText(page).locator('p').first();
      const size = () => paragraph.evaluate(text => getComputedStyle(text).fontSize);
      await expect.poll(size).toBe('17px');
      await fullText(page).locator('html').evaluate(root => window.scrollTo(0, (root.scrollHeight - window.innerHeight) / 2));
      await expect(page.getByTestId('read-progress')).toHaveAttribute('aria-valuenow', /^(49|50|51)$/);
      await page.getByTestId('read-text-size').tap();
      await page.getByTestId('read-size-large').tap();
      await expect.poll(size).toBe('20px');
      await page.waitForTimeout(400);
      await expect(page.getByTestId('read-progress'), 'the place stays').toHaveAttribute('aria-valuenow', /^(4[5-9]|5[0-5])$/);
      await expectFrameFits(fullText(page), 'the full text in the large size');
      await page.getByTestId('read-size-small').tap();
      await expect.poll(size).toBe('16px');
      await page.getByTestId('read-size-large').tap();
      await page.keyboard.press('Escape');
      await openSegment(page, 'short');
      await expect(page.getByTestId('read-short').locator('p').first()).toHaveCSS('font-size', '20px');
      await page.reload();
      await expect(page.getByTestId('read-short').locator('p').first()).toHaveCSS('font-size', '20px');
      await expectNoHorizontalOverflow(page, 'short in the large size');
      expect(pageErrors(backend)).toEqual([]);
    });

    test('lists the contents and jumps to a heading', async ({ page }) => {
      const backend = await mockReading(page);
      await load(page, SERVERS);
      await openSegment(page, 'contents');
      const headings = page.getByTestId('read-contents').getByRole('button');
      await expect(headings).toHaveText([SERVERS_TITLE, 'What runs where', 'How a request finds its server', 'Decisions',
        'Who changes the active server?', 'When are the servers updated?', 'Next steps']);
      await expectNoHorizontalOverflow(page, 'contents');
      await headings.filter({ hasText: 'How a request finds its server' }).tap();
      const heading = fullText(page).getByRole('heading', { name: 'How a request finds its server' });
      await expect.poll(() => heading.evaluate(element => Math.round(element.getBoundingClientRect().top))).toBeLessThanOrEqual(24);
      expect(await heading.evaluate(element => element.getBoundingClientRect().top)).toBeGreaterThanOrEqual(0);
      expect(pageErrors(backend)).toEqual([]);
    });

    test('shows a Markdown document with the same tools', async ({ page }) => {
      const backend = await mockReading(page);
      await load(page, NOTES);
      await openSegment(page, 'full');
      const region = page.getByTestId('dossier-report-markdown');
      await expect(region.getByRole('heading', { name: NOTES_TITLE })).toBeVisible();
      await expect(region).not.toContainText('**');
      await expect(region.locator('p').first()).toHaveCSS('font-size', '17px');
      const table = await region.locator('table').evaluate(element => element.scrollWidth - element.clientWidth);
      expect(table, 'the wide table scrolls inside itself').toBeGreaterThan(20);
      expect(await region.evaluate(element => element.scrollWidth - element.clientWidth)).toBe(0);
      await region.evaluate(element => { element.scrollTop = (element.scrollHeight - element.clientHeight) / 2; });
      await expect(page.getByTestId('read-progress')).toHaveAttribute('aria-valuenow', /^(49|50|51)$/);
      await page.reload();
      await expect.poll(() => region.evaluate(element => element.scrollTop / (element.scrollHeight - element.clientHeight))).toBeGreaterThan(0.45);
      await openSegment(page, 'contents');
      await page.getByTestId('read-contents').getByRole('button', { name: 'While you write' }).tap();
      await expect.poll(() => region.evaluate(element => Math.round(
        [...element.querySelectorAll('h2')].find(heading => heading.textContent === 'While you write')!.getBoundingClientRect().top
        - element.getBoundingClientRect().top))).toBeLessThanOrEqual(2);
      await page.getByTestId('read-text-size').tap();
      await page.getByTestId('read-size-large').tap();
      await expect(region.locator('p').first()).toHaveCSS('font-size', '20px');
      expect(pageErrors(backend)).toEqual([]);
    });

    test('answers one of two questions and keeps an unsent answer on the device', async ({ page }) => {
      const backend = await mockReading(page);
      await load(page, SERVERS);
      await openSegment(page, 'full');
      await page.getByTestId('read-answer').tap();
      const questions = page.getByTestId('read-question');
      await expect(questions).toHaveCount(2);
      await expect(questions.first()).toContainText('Question 1 of 2');
      await expect(questions.first()).toBeInViewport();
      await expect(questions.first()).toContainText('Recommended. Nobody has to be awake for it.');
      await expect(page.getByTestId('read-send'), 'a recommendation is not an answer').toHaveCount(0);

      await questions.first().getByRole('radio', { name: 'The Studio does it on its own' }).tap();
      await expect(page.getByTestId('read-send')).toHaveText('Send 1 answer');
      await expectNoHorizontalOverflow(page, 'send button');
      await page.reload();
      await expect(questions.first().getByRole('radio', { name: 'The Studio does it on its own' })).toHaveAttribute('aria-checked', 'true');
      await expectNoHorizontalOverflow(page, 'questions');
      expect(backend.prepared).toEqual([]);

      // The phone view holds no live connection; after its grace period that must not count as an outage and block the answer.
      await page.waitForTimeout(4_500);
      await page.getByTestId('read-send').tap();
      await expect(page.getByTestId('read-sent')).toHaveText('Your answer is saved.');
      await expect(questions).toHaveCount(1);
      await expect(questions.first()).toContainText('When are the servers updated?');
      expect(backend.prepared).toHaveLength(1);
      expect(backend.prepared[0]).toMatchObject({
        outcome: 'record-only', expectedRevision: 'revision-1', expectedFingerprint: 'fingerprint-1',
        responses: [{ decisionId: 'switch', selectedOptionIds: ['auto'] }],
      });
      expect(boardTraffic(backend)).toEqual([]);
      expect(pageErrors(backend)).toEqual([]);
    });

    test('says what is wrong when a document or the server cannot be reached', async ({ page }) => {
      const backend = await mockReading(page);
      await load(page, `/#/m/read/${PROJECT.id}/gone-away`);
      await expect(page.getByText('This document is not here any more.')).toBeVisible();
      await expectNoHorizontalOverflow(page, 'gone');
      const document = `**/api/projects/${encodeURIComponent(PROJECT.name)}/workbenches/${SERVERS_ID}`;
      await page.route(document, route => route.abort('internetdisconnected'));
      await load(page, SERVERS);
      await expect(page.getByTestId('mobile-state-offline')).toBeVisible();
      await page.unroute(document);
      await page.route(document, route => json(route, serversDocument([])));
      await page.getByTestId('mobile-state-retry').tap();
      await expect(page.getByTestId('mobile-page-title')).toHaveText(SERVERS_TITLE);
      // A project alone has no page.
      await load(page, `/#/m/read/${PROJECT.id}`);
      await expect(page).toHaveURL(/#\/m\/read$/);
      expect(pageErrors(backend)).toEqual([]);
    });

    test('opens a release page and a report in the same reader', async ({ page }) => {
      const backend = await mockReading(page);
      await page.goto('/#/m/read');
      await rows(page, 'new').filter({ hasText: 'version 2.4.0' }).tap();
      await expect(page.getByTestId('mobile-page-title')).toHaveText('What changed in version 2.4.0');
      await openSegment(page, 'full');
      await expect(page.getByTestId('dossier-report-markdown')).toContainText('The Studio has four pages for the phone.');
      await page.getByTestId('mobile-page-back').tap();
      await rows(page, 'new').filter({ hasText: 'Report from Quality' }).tap();
      await expect(page.getByTestId('read-short')).toContainText('All checks passed.');
      await openSegment(page, 'full');
      await expect(page.getByTestId('dossier-report-markdown')).toContainText('It needs about four seconds on a phone.');
      expect(boardTraffic(backend)).toEqual([]);
      expect(pageErrors(backend)).toEqual([]);
    });
  });
}

test.describe('screenshots at 390x844', () => {
  test.use({ viewport: PHONES[0], hasTouch: true, isMobile: true, reducedMotion: 'reduce' });

  for (const theme of ['light', 'dark'] as const) {
    test(`every state in ${theme}`, async ({ page }) => {
      const backend = await mockReading(page);
      await setTheme(page, theme);
      const shot = (name: string) => capture(page, `${name}--${theme}`);
      const frame = fullText(page);

      await page.goto('/#/m/read');
      await expect(rows(page, 'new')).toHaveCount(4);
      await shot('list-first-visit');
      await rows(page, 'questions').first().tap();
      await expect(page.getByTestId('read-short')).toBeVisible();
      await shot('document-short');
      await openSegment(page, 'contents');
      await shot('document-contents');
      await openSegment(page, 'full');
      await expect(frame.locator('[data-studio-reading-scroll] table')).toHaveCount(1);
      await shot('document-full');
      await frame.locator('table').evaluate(table => table.scrollIntoView({ block: 'center' }));
      await expect(page.getByTestId('read-progress')).not.toHaveAttribute('aria-valuenow', '0');
      await shot('document-full-table');
      await frame.locator('img').evaluate(image => image.scrollIntoView({ block: 'center' }));
      await expect(page.getByTestId('read-minutes')).not.toHaveText('8 minutes left');
      await shot('document-full-picture');
      await frame.locator('[data-decision-id="switch"]').evaluate(question => question.scrollIntoView({ block: 'start' }));
      await shot('document-full-question');
      await page.getByTestId('read-text-size').tap();
      await page.getByTestId('read-size-large').tap();
      await shot('text-size');
      await page.keyboard.press('Escape');
      await shot('document-full-large');
      await page.getByTestId('read-text-size').tap();
      await page.getByTestId('read-size-medium').tap();
      await page.keyboard.press('Escape');

      await page.getByTestId('read-answer').tap();
      await page.getByRole('radio', { name: 'The Studio does it on its own' }).tap();
      await shot('question-answered');
      await page.route('**/decisions/prepare', route => route.fulfill({ status: 409, contentType: 'application/json', body: '{}' }));
      await page.getByTestId('read-send').tap();
      await expect(page.getByTestId('read-send-error')).toBeVisible();
      await expect(page.getByTestId('read-send')).toBeEnabled();
      await expect(page.getByTestId('read-send-error')).toBeInViewport();
      await shot('question-send-failed');
      await page.unroute('**/decisions/prepare');
      await page.getByTestId('read-send').tap();
      await expect(page.getByTestId('read-sent')).toBeVisible();
      await expect(page.getByTestId('read-sent')).toBeInViewport();
      await shot('question-sent');

      await page.getByTestId('mobile-page-back').tap();
      await expect(page.getByTestId('read-continue')).toBeVisible();
      await expect(rows(page, 'new')).toHaveCount(4);
      await shot('list');
      await page.getByTestId('read-section-plan').scrollIntoViewIfNeeded();
      await shot('list-by-kind');
      await page.getByTestId('read-search').fill('server');
      await expect(page.getByTestId('read-results')).toBeVisible();
      await shot('search');
      await page.getByTestId('read-search').fill('nothing like this');
      await shot('search-empty');

      await load(page, NOTES);
      await openSegment(page, 'full');
      await expect(page.getByTestId('dossier-report-markdown').locator('table')).toBeVisible();
      await shot('markdown-full');
      await load(page, `/#/m/read/releases/${PROJECT.id}/v2.4.0`);
      await openSegment(page, 'full');
      await expect(page.getByTestId('dossier-report-markdown')).toContainText('four pages');
      await shot('release-full');
      await load(page, `/#/m/read/${PROJECT.id}/gone-away`);
      await expect(page.getByText('This document is not here any more.')).toBeVisible();
      await shot('document-gone');

      const brief = /\/api\/workbenches\?view=brief$/;
      let answer: () => void = () => undefined;
      const held = new Promise<void>(resolve => { answer = resolve; });
      await page.route(brief, async route => { await held; await route.abort('internetdisconnected'); });
      await emptyCopy(page);
      await load(page, '/#/m/read');
      await expect(page.getByTestId('mobile-state-loading')).toBeVisible();
      await shot('list-loading');
      answer();
      await expect(page.getByTestId('mobile-state-offline')).toBeVisible();
      await shot('list-offline');
      await page.route(brief, route => json(route, { count: 0, projects: [] }));
      await page.route(/\/api\/workspaces$/, route => json(route, []));
      await load(page, '/#/m/read');
      await expect(page.getByText('There are no documents yet.')).toBeVisible();
      await shot('list-empty');
      expect(pageErrors(backend)).toEqual([]);
    });
  }
});
