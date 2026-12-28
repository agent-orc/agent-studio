import { setTheme, setThemeThroughControl } from '../helpers/theme';
import { test, expect, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';

const states = [
  { name: 'green', developState: 'green', count: 0, lineStop: null, tone: 'success', label: 'Develop green' },
  { name: 'quarantined', developState: 'green', count: 2, lineStop: null, tone: 'warning', label: 'Develop green · 2 quarantined' },
  { name: 'running', developState: 'running', count: 0, lineStop: null, tone: 'running', label: 'Develop running' },
  { name: 'not-verified', developState: 'inconclusive', count: 0, lineStop: null, tone: 'neutral', buttonTone: 'success', label: 'Develop not verified' },
  { name: 'sorting-failures', developState: 'red', count: 2, lineStop: null, tone: 'warning', buttonTone: 'success', label: 'Develop not verified · 2 quarantined' },
  { name: 'stopped', developState: 'red', count: 0, lineStop: 'Base suite failed twice', tone: 'danger', label: 'Last full run failed' },
];
for (const state of states) {
  test(`develop ${state.name} uses shared theme tokens at desktop and phone widths`, async ({ page }) => {
    await page.route('**/api/develop-states', route => route.fulfill({ json: [{
      project: 'Agent Studio Worktree', developState: state.developState, lastGreenSha: 'a'.repeat(40),
      quarantinedCount: state.count, lineStop: state.lineStop,
      quarantines: state.count ? [{ id: 'held', test: 'FixtureTests.Concurrent', kind: 'held', expiresAtUtc: '2026-11-27T12:00:00Z' },
        { id: 'report', test: 'ReviewTests.Mixed', kind: 'report-only', expiresAtUtc: '2026-12-02T12:00:00Z' }] : [],
    }] }));
    await page.route('**/api/system/version', route => route.fulfill({ json: { version: '0.9.5', commit: 'b'.repeat(40) } }));
    await page.goto('/');
    // AGT-5402: from 768 px one live state button carries develop; its panel holds the indicator.
    const live = page.getByTestId('studio-live-deploy');
    const more = page.getByTestId('studio-topbar-more');
    const indicator = page.getByTestId('board-develop-state');
    for (const width of [1280, 1024, 390]) {
      await page.setViewportSize({ width, height: 844 });
      for (const theme of ['light', 'dark'] as const) {
        await setThemeThroughControl(page, theme);
        if (width === 390) {
          await more.click();
        } else {
          await expect(live).toHaveText(state.lineStop ? 'Live 0.9.5 · Last full run failed' : 'Live 0.9.5');
          await expect(page.getByTestId('studio-live-state')).toHaveAttribute('data-tone', state.buttonTone ?? state.tone);
          await live.click();
        }
        await expect(indicator).toHaveText(state.label);
        await expect(indicator).toHaveAttribute('data-tone', state.tone);
        const colors = await indicator.evaluate(element => {
          const css = getComputedStyle(element);
          const probe = document.createElement('span');
          probe.style.color = css.getPropertyValue('--status-tone');
          element.append(probe);
          const expected = getComputedStyle(probe).color;
          probe.remove();
          return { actual: css.color, expected, token: css.getPropertyValue('--status-tone').trim(), background: css.backgroundColor };
        });
        expect(colors.token).not.toBe('');
        expect(colors.actual).toBe(colors.expected);
        // Neutral is the shared indicator's outlined form without a tint.
        if (state.tone === 'neutral') expect(colors.background).toBe('rgba(0, 0, 0, 0)');
        else expect(colors.background).not.toBe('rgba(0, 0, 0, 0)');
        if (state.count) {
          await indicator.hover();
          const developTooltip = page.getByRole('tooltip').filter({ hasText: 'last green develop SHA' });
          await expect(developTooltip).toContainText('FixtureTests.Concurrent · held · ends 2026-11-27');
          await expect(developTooltip).toContainText('ReviewTests.Mixed · report-only');
        }
        if (process.env.JOB_RESULTS_DIR && width !== 390) {
          mkdirSync(process.env.JOB_RESULTS_DIR, { recursive: true });
          await page.getByTestId('studio-live-panel').screenshot({ path: join(process.env.JOB_RESULTS_DIR, `develop-${state.name}-panel-${width}-${theme}.png`) });
        }
        if (width === 390) await more.click();
        else await page.keyboard.press('Escape');
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        const collisions = await page.getByTestId('studio-titlebar').evaluate(element => {
          const buttons = Array.from(element.querySelectorAll('button')).map(button => ({
            label: button.getAttribute('aria-label') || button.textContent?.trim(), rect: button.getBoundingClientRect(),
          })).filter(button => button.rect.width > 0 && button.rect.height > 0);
          return buttons.flatMap((button, index) => buttons.slice(index + 1).filter(other =>
            button.rect.left < other.rect.right - 1 && button.rect.right > other.rect.left + 1
            && button.rect.top < other.rect.bottom - 1 && button.rect.bottom > other.rect.top + 1,
          ).map(other => `${button.label} overlaps ${other.label}`));
        });
        expect(collisions).toEqual([]);
        expect(await page.getByTestId('studio-titlebar').evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
        if (process.env.JOB_RESULTS_DIR) {
          mkdirSync(process.env.JOB_RESULTS_DIR, { recursive: true });
          await page.getByTestId('studio-titlebar').screenshot({ path: join(process.env.JOB_RESULTS_DIR, `develop-${state.name}-${width}-${theme}.png`) });
        }
      }
    }
  });
}

/** Opens the live panel for one develop row at the given width. */
async function openLivePanel(page: Page, width: number, row: object, button: string, tone: string) {
  // Below 768 px the shell shows develop in its More panel instead of this control.
  // Keep the desktop control mounted so its panel can be measured at phone width.
  await page.addInitScript(() => {
    const real = window.matchMedia.bind(window);
    window.matchMedia = query => real(query === '(width < 768px)' ? 'not all' : query);
  });
  await page.route('**/api/develop-states', route => route.fulfill({ json: [{ project: 'Agent Studio Worktree', ...row }] }));
  await page.route('**/api/system/version', route => route.fulfill({ json: {
    version: '0.9.5', commit: 'b'.repeat(40), deployedAt: '2026-12-27T08:30:00Z' } }));
  await page.setViewportSize({ width: 1440, height: 844 });
  await page.goto('/');
  await expect(page.getByTestId('studio-live-deploy')).toHaveText(button);
  await expect(page.getByTestId('studio-live-state')).toHaveAttribute('data-tone', tone);
  await page.getByTestId('studio-live-deploy').click();
  if (width < 768) {
    await page.addStyleTag({ content: '.studio-topbar__tools { display: flex !important; justify-content: flex-end; }' });
    await page.setViewportSize({ width, height: 844 });
  }
  const panel = page.getByTestId('studio-live-panel');
  const box = (await panel.boundingBox())!;
  expect(box.x).toBeGreaterThanOrEqual(0);
  expect(box.x + box.width).toBeLessThanOrEqual(width);
  expect(await panel.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
  return box;
}

async function captureThemes(page: Page, name: string) {
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    if (process.env.JOB_RESULTS_DIR) {
      mkdirSync(process.env.JOB_RESULTS_DIR, { recursive: true });
      await page.screenshot({ path: join(process.env.JOB_RESULTS_DIR, `${name}-${theme}.png`), animations: 'disabled' });
    }
  }
}

const WAITS = 'Waiting 00.11:22:08: coding slots 4/5 in use, above the post-merge share of 50%';
for (const width of [1440, 390]) {
  test(`the live panel names why the next full run waits at ${width} px`, async ({ page }) => {
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    const box = await openLivePanel(page, width, {
      developState: 'inconclusive', lineStop: null, lastGreenSha: '8e942d64d731aec8a95568eea5f67f2616426fb4',
      pendingWindow: { tipSha: 'a441d473b2abab1d759de416146a045b3513441f', openedAtUtc: '2026-12-26T20:23:51+00:00',
        admissionReason: WAITS, starved: true },
    }, 'Live 0.9.5', 'success');
    await expect(page.getByTestId('board-develop-state')).toHaveText('Develop not verified');
    const waits = page.getByTestId('studio-live-develop-waits');
    await expect(waits).toHaveText(`Next full run: ${WAITS}`);
    const line = (await waits.boundingBox())!;
    const lastGreen = (await page.getByText('Last green').boundingBox())!;
    expect(line.x + line.width).toBeLessThanOrEqual(box.x + box.width);
    expect(line.y).toBeGreaterThanOrEqual(lastGreen.y + lastGreen.height);
    await captureThemes(page, `live-panel-not-verified-${width}`);
    expect(errors).toEqual([]);
  });

  test(`the live panel names what failed in the last full run at ${width} px`, async ({ page }) => {
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    const lineStop = 'Legacy red receipt without per-test confirmation evidence.';
    await openLivePanel(page, width, {
      developState: 'red', lineStop, lastGreenSha: '8e942d64d731aec8a95568eea5f67f2616426fb4',
      lastRed: { runId: 'a37d8a4848b24bd599bd276041a2ae1e', tipSha: '66802627d'.padEnd(40, '0'), finishedAtUtc: '2026-12-27T08:57:00Z',
        failedCommands: ['npm --prefix frontend run test:unit -- --shard=1/3', 'npm --prefix frontend run test:unit -- --shard=2/3',
          'npm --prefix frontend run test:unit -- --shard=3/3'], failedCommandCount: 3 },
      pendingWindow: { tipSha: 'a441d473b2abab1d759de416146a045b3513441f', openedAtUtc: '2026-12-26T20:23:51+00:00',
        admissionReason: WAITS, starved: true },
    }, 'Live 0.9.5 · Last full run failed', 'danger');
    const lines = [page.getByTestId('board-develop-state'), page.getByTestId('studio-live-develop-failed'),
      page.getByTestId('studio-live-develop-run'), page.getByTestId('studio-live-develop-effect'),
      page.getByTestId('studio-live-develop-waits')];
    await expect(lines[0]).toHaveText('Last full run failed');
    await expect(lines[1]).toHaveText('Failed: npm --prefix frontend run test:unit -- --shard=1/3 and 2 more');
    await expect(lines[2]).toHaveText(/^Run of Dec 27, 2026, .+ on 66802627d000$/);
    await expect(lines[3]).toHaveText('Blocks new releases until a full run is green.');
    await expect(page.getByTestId('studio-live-panel')).not.toContainText(lineStop);
    const boxes = await Promise.all(lines.map(async line => (await line.boundingBox())!));
    for (let index = 1; index < boxes.length; index++)
      expect(boxes[index].y).toBeGreaterThanOrEqual(boxes[index - 1].y + boxes[index - 1].height);
    await captureThemes(page, `live-panel-last-full-run-failed-${width}`);
    await lines[0].hover();
    await expect(page.getByRole('tooltip').filter({ hasText: lineStop })).toBeVisible();
    expect(errors).toEqual([]);
  });
}
