import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { PROJECT, openCard, plantConcept, servePrototypes, type Planted } from '../helpers/concept-card';
import type { Theme } from '../helpers/theme';

// AGT-5027: the HTML previews of a concept delivery open in embedded browser frames
// on the Concept tab, one frame or two side by side, with viewport width, reload,
// source view, open in a new tab, maximize (Esc returns), adjustable height and a
// session-only form for an HTML file or URL. Agent-made HTML runs sandboxed on an
// opaque origin. Runs on the isolated demo stack with a real backend; no route is mocked.
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5027'));
const VIEWPORTS = [{ width: 1440, height: 900 }, { width: 390, height: 844 }] as const;
const THEMES: Theme[] = ['light', 'dark'];

/** The second HTML file of the Dossier: it reports its origin, whether it reaches the Studio, and its width. */
const MOCKUP = `<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><title>Export list mockup</title>
<style>
  body { margin: 0; font-family: system-ui, sans-serif; background: #f6f7f9; color: #1d2230; }
  header { padding: 16px 24px; background: #2f5bd3; color: #fff; }
  main { display: grid; grid-template-columns: repeat(3, 1fr); gap: 12px; padding: 24px; }
  .row { padding: 12px; border: 1px solid #d5d9e2; border-radius: 6px; background: #fff; }
  @media (max-width: 600px) { main { grid-template-columns: 1fr; } }
</style></head>
<body>
<header><h1>Rendered exports</h1><p id="probe">Origin <span id="origin">pending</span>, Studio <span id="parent">pending</span>, width <span id="width">0</span></p></header>
<main><div class="row">Report March, expires in 30 days</div><div class="row">Report April, expires in 30 days</div><div class="row">Report May, expires in 30 days</div></main>
<script>
  document.getElementById('origin').textContent = String(self.origin);
  var reached = 'blocked';
  try { reached = parent.document.title ? 'reachable' : 'reachable'; } catch (error) { reached = 'blocked'; }
  document.getElementById('parent').textContent = reached;
  var stamp = function () { document.getElementById('width').textContent = String(window.innerWidth); };
  stamp(); window.addEventListener('resize', stamp);
</script>
</body></html>
`;

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(300_000);

test.beforeEach(() => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
});

test('the Concept tab lists both HTML files, frames them sandboxed and compares two side by side', async ({ page, context }) => {
  const concept = await plantPreviewConcept('frames');
  await page.setViewportSize(VIEWPORTS[0]);
  await openPreviews(page, concept, 'light');
  const previews = page.getByTestId('concept-previews');

  // Both HTML files of the Dossier folder are listed; the entry page is framed first.
  const options = previews.getByTestId('concept-preview-option');
  await expect(options).toHaveCount(2);
  await expect(options.nth(0)).toHaveAttribute('data-preview-id', 'file:index.html');
  await expect(options.nth(1)).toHaveAttribute('data-preview-id', 'file:mockups/export-list.html');
  await expect(previews.getByTestId('concept-preview-frame')).toHaveCount(1);
  await expect(previews.getByTestId('concept-preview-address')).toContainText(`docs/${concept.slug}/index.html`);

  // The mockup runs its script on an opaque origin and cannot reach the Studio.
  await options.nth(1).click();
  const frame = previews.getByTestId('concept-preview-iframe');
  await expect(frame).toHaveAttribute('sandbox', 'allow-scripts');
  const inner = page.frameLocator('[data-testid="concept-preview-iframe"]');
  await expect(inner.locator('#origin')).toHaveText('null', { timeout: 30_000 });
  await expect(inner.locator('#parent')).toHaveText('blocked');

  // Viewport width: the framed page reports the width it is given.
  for (const width of [1440, 768, 390]) {
    await previews.getByTestId(`concept-preview-viewport-${width}`).click();
    await expect(inner.locator('#width')).toHaveText(String(width));
  }
  await previews.getByTestId('concept-preview-viewport-fit').click();

  // Height is adjustable.
  await previews.getByTestId('concept-preview-height').fill('800');
  await expect(previews.getByTestId('concept-preview-stage')).toHaveCSS('height', '800px');

  // Reload creates the frame anew.
  const before = await frame.getAttribute('data-reload');
  await previews.getByTestId('concept-preview-reload').click();
  await expect(frame).not.toHaveAttribute('data-reload', before ?? '0');
  await expect(inner.locator('#origin')).toHaveText('null');

  // Source view shows the delivered file as text.
  await previews.getByTestId('concept-preview-source').click();
  await expect(previews.getByTestId('concept-preview-source-view')).toContainText('<title>Export list mockup</title>');
  await previews.getByTestId('concept-preview-source').click();

  // Open in a new tab: the file route serves it sandboxed there too.
  const [tab] = await Promise.all([context.waitForEvent('page'), previews.getByTestId('concept-preview-open-tab').click()]);
  const served = await tab.waitForResponse(response => response.url().includes('/previews/mockups/export-list.html'))
    .catch(() => null);
  await tab.waitForLoadState('domcontentloaded');
  expect(tab.url()).toContain(`/api/projects/${encodeURIComponent(PROJECT)}/workbenches/${concept.slug}/previews/mockups/export-list.html`);
  const headers = served ? await served.allHeaders() : await (await tab.request.get(tab.url())).headers();
  expect(headers['content-security-policy']).toContain('sandbox allow-scripts');
  expect(headers['content-security-policy']).not.toContain('allow-same-origin');
  await expect(tab.locator('#origin')).toHaveText('null');
  await tab.close();

  // Maximize covers the viewport; Esc returns.
  await previews.getByTestId('concept-preview-maximize').click();
  await expect(previews.getByTestId('concept-preview-frame')).toHaveAttribute('role', 'dialog');
  const box = await previews.getByTestId('concept-preview-frame').boundingBox();
  expect(box).toMatchObject({ x: 0, y: 0, width: VIEWPORTS[0].width, height: VIEWPORTS[0].height });
  await capture(page, 'concept-previews-maximized-light-1440');
  await page.keyboard.press('Escape');
  await expect(previews.getByTestId('concept-preview-frame')).not.toHaveAttribute('role', 'dialog');
  expect((await previews.getByTestId('concept-preview-frame').boundingBox())!.width).toBeLessThan(VIEWPORTS[0].width);

  // Compare: two frames side by side, each with its own selector, once the pane is
  // wide enough for both (the pane's own maximize widens it).
  await widenConceptPane(page);
  await previews.getByTestId('concept-preview-mode-compare').click();
  const frames = previews.getByTestId('concept-preview-frame');
  await expect(frames).toHaveCount(2);
  await previews.getByTestId('concept-preview-select-left').selectOption('file:index.html');
  await previews.getByTestId('concept-preview-select-right').selectOption('file:mockups/export-list.html');
  await expect(frames.nth(0)).toHaveAttribute('data-preview-id', 'file:index.html');
  await expect(frames.nth(1)).toHaveAttribute('data-preview-id', 'file:mockups/export-list.html');
  const [left, right] = [await frames.nth(0).boundingBox(), await frames.nth(1).boundingBox()];
  expect(right!.x).toBeGreaterThan(left!.x + left!.width - 1);
  expect(Math.abs(right!.y - left!.y)).toBeLessThan(2);
  for (const sandbox of await previews.getByTestId('concept-preview-iframe').evaluateAll(
    elements => elements.map(element => element.getAttribute('sandbox'))))
    expect(sandbox).toBe('allow-scripts');
  await capture(page, 'concept-previews-compare-light-1440');
});

test('an HTML file or URL added for the session is listed and gone after a reload', async ({ page }) => {
  const concept = await plantPreviewConcept('session');
  await page.setViewportSize(VIEWPORTS[0]);
  await openPreviews(page, concept, 'light');
  const previews = page.getByTestId('concept-previews');
  const options = previews.getByTestId('concept-preview-option');
  await expect(options).toHaveCount(2);

  // An HTML file goes in as srcdoc with the same sandbox.
  await previews.getByTestId('concept-preview-add-open').click();
  await previews.getByTestId('concept-preview-add-title').fill('Session draft');
  await previews.getByTestId('concept-preview-add-file').setInputFiles({
    name: 'draft.html', mimeType: 'text/html',
    buffer: Buffer.from('<h1 id="draft">Session draft</h1><p id="origin"></p><script>document.getElementById("origin").textContent = String(self.origin)</script>'),
  });
  await previews.getByTestId('concept-preview-add-submit').click();
  await expect(options).toHaveCount(3);
  await expect(options.nth(2)).toContainText('Session draft');
  const frame = previews.getByTestId('concept-preview-iframe');
  await expect(frame).toHaveAttribute('sandbox', 'allow-scripts');
  const inner = page.frameLocator('[data-testid="concept-preview-iframe"]');
  await expect(inner.locator('#draft')).toHaveText('Session draft');
  await expect(inner.locator('#origin')).toHaveText('null');

  // A URL outside https and Studio paths is refused; a Studio path is added.
  await previews.getByTestId('concept-preview-add-open').click();
  await previews.getByTestId('concept-preview-add-kind-url').click();
  await previews.getByTestId('concept-preview-add-url').fill('http://example.com/plain');
  await previews.getByTestId('concept-preview-add-submit').click();
  await expect(previews.getByTestId('concept-preview-add-error')).toBeVisible();
  const studioPath = `/api/projects/${encodeURIComponent(PROJECT)}/workbenches/${concept.slug}/previews/mockups/export-list.html`;
  await previews.getByTestId('concept-preview-add-title').fill('Mockup by address');
  await previews.getByTestId('concept-preview-add-url').fill(studioPath);
  await previews.getByTestId('concept-preview-add-submit').click();
  await expect(options).toHaveCount(4);
  await expect(previews.getByTestId('concept-preview-address')).toContainText(studioPath);
  await expect(inner.locator('#origin')).toHaveText('null', { timeout: 30_000 });
  await capture(page, 'concept-previews-session-light-1440');

  // Nothing was stored: a reload lists the delivered files only.
  await page.reload();
  await openPreviews(page, concept, 'light', false);
  await expect(page.getByTestId('concept-preview-option')).toHaveCount(2);
  await expect(page.getByTestId('concept-preview-option').filter({ hasText: 'Session draft' })).toHaveCount(0);
});

test('the previews in light and dark at 1440 and 390 px beside the prototype', async ({ page }) => {
  const concept = await plantPreviewConcept('captures');
  const prototype = await servePrototypes();
  try {
    for (const theme of THEMES) {
      for (const viewport of VIEWPORTS) {
        await page.setViewportSize(viewport);
        await openPreviews(page, concept, theme);
        const previews = page.getByTestId('concept-previews');
        await previews.getByTestId('concept-preview-mode-compare').click();
        await expect(previews.getByTestId('concept-preview-frame')).toHaveCount(2);
        await previews.getByTestId('concept-preview-select-right').selectOption('file:mockups/export-list.html');
        await expect(page.frameLocator('[data-testid="concept-preview-iframe"] >> nth=1').locator('#origin'))
          .toHaveText('null', { timeout: 30_000 });
        const box = await previews.boundingBox();
        expect(box!.x).toBeGreaterThanOrEqual(0);
        expect(box!.x + box!.width).toBeLessThanOrEqual(viewport.width + 1);
        await expect(page.frameLocator('[data-testid="concept-preview-iframe"] >> nth=0').locator('h1'))
          .toHaveText('Export retention concept', { timeout: 30_000 });
        await settleFrames(page, previews);
        await capture(page, `concept-previews-${theme}-${viewport.width}`);
        if (viewport.width >= 1024) {
          await widenConceptPane(page);
          await expect(previews.getByTestId('concept-preview-frame')).toHaveCount(2);
          await settleFrames(page, previews);
          await capture(page, `concept-previews-wide-pane-${theme}-${viewport.width}`);
          await page.getByTestId('pane-prompt-header').getByTestId('pane-header-maximize').click();
        }
        await capturePrototype(page, prototype.url, theme, viewport.width);
      }
    }
  } finally {
    await new Promise<void>(done => prototype.server.close(() => done()));
  }
});

async function plantPreviewConcept(label: string): Promise<Planted> {
  return plantConcept(`previews-${label}`, { 'mockups/export-list.html': MOCKUP });
}

async function openPreviews(page: Page, concept: Planted, theme: Theme, navigate = true): Promise<void> {
  if (navigate) await openCard(page, concept, theme);
  else {
    const conceptTab = page.getByTestId('prompt-tab-concept');
    await expect(conceptTab).toBeVisible({ timeout: 30_000 });
    if (await conceptTab.getAttribute('aria-selected') !== 'true') await conceptTab.click();
  }
  const previews = page.getByTestId('concept-previews');
  await expect(previews).toBeVisible({ timeout: 30_000 });
  await expect(previews.getByTestId('concept-preview-option').first()).toBeVisible({ timeout: 30_000 });
}

/**
 * Scrolls the previews into view and waits until the first frame's heading is in
 * view. A sandboxed frame paints out of process, so one short settle follows
 * before the capture; the assertions above never depend on it.
 */
async function settleFrames(page: Page, previews: ReturnType<Page['getByTestId']>): Promise<void> {
  await previews.getByTestId('concept-preview-frame').first().scrollIntoViewIfNeeded();
  await expect(page.frameLocator('[data-testid="concept-preview-iframe"] >> nth=0').locator('h1')).toBeInViewport();
  await page.waitForTimeout(500);
}

/** The Concept tab shares the detail view with other panes; its maximize gives it the full width. */
async function widenConceptPane(page: Page): Promise<void> {
  const maximize = page.getByTestId('pane-prompt-header').getByTestId('pane-header-maximize');
  if (await maximize.getAttribute('aria-label') === 'Maximize') await maximize.click();
  await expect(maximize).toHaveAttribute('aria-label', 'Restore');
}

/** The prototype's embedded browser frames in compare mode (Increment 2, AGT-5017). */
async function capturePrototype(page: Page, base: string, theme: Theme, width: number): Promise<void> {
  await page.goto(`${base}/prototype-inc2/index.html#tasks/AGT-5017`);
  const tab = page.locator('[data-cw-tab="preview"]');
  await expect(tab).toBeVisible({ timeout: 30_000 });
  await tab.click();
  await page.locator('[data-cw-compare="1"]').click();
  if (theme === 'dark') await page.locator('#themeToggleBtn').click();
  await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
  await expect(page.locator('.cw-iframe-pane')).toHaveCount(2);
  await page.screenshot({ path: join(RESULTS, `prototype-inc2-concept-previews-${theme}-${width}.png`) });
}

async function capture(page: Page, name: string): Promise<void> {
  await page.screenshot({ path: join(RESULTS, `${name}.png`) });
}
