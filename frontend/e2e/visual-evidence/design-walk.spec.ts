import { copyFile, mkdir, mkdtemp, readFile, rename, rm, writeFile } from 'node:fs/promises';
import { dirname, join, resolve } from 'node:path';
import { test, expect } from '../fixtures/dev-backend';
import { setTheme } from '../helpers/theme';

const root = resolve(__dirname, '../../..');
const references = join(root, 'docs/design/reference');
const project = 'PROJ-001';
const themes = ['light', 'dark'] as const;
const titles: Record<string, RegExp> = {
  overview: /Overview/, taskboard: /Board/, projects: /Projects/, decisions: /Decisions|Decision Desk/,
  chat: /Chat sessions/, documents: /Documents/, wiki: /Wiki/, goals: /Goals/, team: /Team/,
  instructions: /Instructions/, development: /Development/, delivery: /Delivery/, operations: /Operations/,
  insights: /Cycle time/i, users: /Users/, installation: /Installation/, settings: /Workspace settings/,
};

test.use({ demoWorkspace: true, deviceScaleFactor: 1, reducedMotion: 'reduce', trace: 'off', video: 'off' });
test.setTimeout(300_000);

test('captures all pinned Design walk views in both themes', async ({ page, devBackend, baseURL }, testInfo) => {
  const { width, height, views } = JSON.parse(await readFile(join(references, 'routes.json'), 'utf8')) as {
    width: number; height: number; views: { view: string; routes: string[] }[];
  };
  expect(views).toHaveLength(18);
  expect(new Set(views.map(({ view }) => view)).size).toBe(18);
  expect([width, height]).toEqual([1440, 900]);
  const paths = await fetch(new URL('/api/watch-paths', devBackend.baseUrl));
  expect(paths.ok).toBe(true);
  expect((await paths.json() as { name: string }[]).map(({ name }) => name).sort())
    .toEqual(['Demo App', 'Demo Platform']);

  const output = resolve(process.env.DESIGN_WALK_OUTPUT ?? (
    process.env.JOB_RESULTS_DIR
      ? join(process.env.JOB_RESULTS_DIR, `design-walk-${Date.now()}`)
      : testInfo.outputPath('design-walk')
  ));
  await mkdir(dirname(output), { recursive: true });
  const staging = await mkdtemp(output + '.partial-');
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.stack ?? error.message));

  try {
    await mkdir(join(staging, 'reference'));
    await page.setViewportSize({ width, height });
    const origin = new URL(baseURL!);
    expect(['localhost', '127.0.0.1', '[::1]']).toContain(origin.hostname);
    const ready = await page.request.get(new URL('/healthz', origin).href);
    expect(ready.ok()).toBe(true);

    for (const { view, routes } of views) {
      expect(view).toMatch(/^[a-z-]+$/);
      const route = routes[0].replace('<id>', project);
      await page.goto('about:blank');
      const response = await page.goto(route.startsWith('#') ? '/' + route : route, { waitUntil: 'domcontentloaded' });
      expect(response?.ok(), route).toBe(true);
      if (view === 'style-system') {
        await expect(page.getByRole('heading', { name: 'Components', exact: true })).toBeVisible();
        await expect(page.getByTestId('specimen').first()).toBeVisible();
      } else {
        await expect(page.getByTestId('studio-titlebar')).toBeVisible();
        await expect(page.getByTestId('studio-view-title')).toContainText(titles[view]);
        await expect(page.getByTestId('error-dialog-overlay')).toBeHidden();
      }
      // The shell title can render before the lazy view and its demo data.
      await page.waitForLoadState('networkidle', { timeout: 20_000 });
      for (const theme of themes) {
        await setTheme(page, theme);
        await page.emulateMedia({ colorScheme: theme });
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        await page.evaluate(async () => {
          await document.fonts.ready;
          await new Promise<void>(done => requestAnimationFrame(() => requestAnimationFrame(() => done())));
        });
        expect(errors, `Page errors at ${view} (${theme})`).toEqual([]);
        const filename = `${view}-${theme}.png`;
        const png = await page.screenshot({ path: join(staging, filename), animations: 'disabled', caret: 'hide' });
        expect([png.readUInt32BE(16), png.readUInt32BE(20)]).toEqual([width, height]);
        await copyFile(join(references, filename), join(staging, 'reference', filename));
      }
    }
    expect(errors).toEqual([]);
    await copyFile(join(references, 'routes.json'), join(staging, 'routes.json'));
    await copyFile(join(root, 'docs/quality/design/studio-design-rules.md'), join(staging, 'rules.md'));
    await copyFile(join(root, '.agents/skills/studio-design/SKILL.md'), join(staging, 'skill.md'));
    await writeFile(join(staging, 'walk-id'), process.env.DESIGN_WALK_ID ?? 'local');
    await rename(staging, output);
  } finally {
    await rm(staging, { recursive: true, force: true });
  }
});
