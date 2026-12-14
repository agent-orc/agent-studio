import { test, expect, type Page } from '@playwright/test';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

/**
 * Bug `human-decision-needed-bug-navigation-deadend-when-no-task-open`:
 * when every editor tab is closed, the studio shell used to render an
 * empty "Welcome" limbo with no clear way back to the board.
 *
 * The Increment 3 shell (AGT-5019) shows one view at a time and has no tab
 * strip. The cross-project "All projects" board (`board:__all__`) is the view
 * on a fresh boot. The "no dead end" guarantee: with no view at all the shell
 * renders the creative idle empty-state (`studio-empty-state`) inside the
 * welcome screen, which offers explicit ways back in (open project chat /
 * pick a project board), and the sidebar stays available.
 *
 * This spec exercises that recovery path so a regression fails loudly.
 */

const ALL_BOARD_KEY = 'board:__all__';

/** Empty-but-valid GroupedJobs payload (mirrors the service signal default). */
const EMPTY_GROUPED = {
  backlog: [], preparation: [], orchestratorPrep: [],
  ready: [], progress: [], failedPickup: [], review: [], autoReview: [],
  humanReview: [], completed: [], archive: [],
};

async function bootStudio(page: Page): Promise<void> {
  // This spec exercises a purely front-end concern (closable tabs + recovery
  // paths), so it must not depend on a live backend. With the backend down
  // every boot GET 500s and the shell raises a blocking <app-error-dialog>
  // overlay that intercepts pointer events (tab close X). Stub the boot
  // endpoints with empty-but-valid payloads so no overlay ever appears. The
  // stub persists for the page lifetime, covering the initial load, every
  // reload, and background polls. Against a live backend it is a harmless
  // no-data response that does not affect the navigation assertions.
  await page.route('**/api/**', route => {
    const url = route.request().url();
    const json = (body: unknown) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
    // Only these four boot GETs surface a *blocking* error-dialog overlay
    // when they fail; stub them with empty-but-valid payloads.
    if (url.includes('/api/v1/studio/auth/status')) {
      return json({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
    }
    if (url.includes('/api/v1/studio/board')) return json(EMPTY_GROUPED);
    if (url.includes('/api/v1/studio/runner/status')) return json({ projects: {} });
    if (/\/api\/tasks(\?|$)/.test(url)) return json([]);
    if (url.includes('/api/watch-paths')) {
      return json([{ name: 'Agent Software Studio', path: '/workspace/agent-software-studio' }]);
    }
    // Everything else (quota, workspaces, config, …) is left to fail the way
    // the app already handles it — inline, non-blocking. Returning a wrong-
    // shaped success here would crash a consumer (e.g. the header quota cards).
    return route.continue();
  });
  await stubMockedStudioSession(page, { auth: false });

  // Each Playwright test runs in its own fresh browser context, so
  // localStorage already starts empty and the tab-state service seeds the
  // All-projects board tab on construction. We deliberately do NOT register a
  // persistent addInitScript that clears the storage key: such a script
  // re-runs on every navigation, and the seeded tests below set the key and
  // then reload — a persistent clear would wipe the seed before the app boots.
  await page.goto('/');
  await expect(page.getByTestId('app-root')).toBeVisible({ timeout: 15_000 });
}

/** Key of the one view the shell shows, read from its persisted state. */
async function activeViewKey(page: Page): Promise<string | null> {
  return page.evaluate(() =>
    (JSON.parse(localStorage.getItem('atp.studio.tabs.v1') ?? '{}') as { activeKey?: string | null }).activeKey ?? null);
}

test.describe('studio-shell · navigation has no dead end', () => {
  test.setTimeout(45_000);

  test('All-projects board is the view at boot', async ({ page }) => {
    await bootStudio(page);

    await expect.poll(() => activeViewKey(page)).toBe(ALL_BOARD_KEY);
    await expect(page.getByTestId('studio-nav-taskboard')).toHaveAttribute('aria-current', 'page');
    await expect(page.getByTestId('studio-view-title')).toContainText('Board');
  });

  test('no open view reveals the creative idle empty-state, not blank limbo', async ({ page }) => {
    await bootStudio(page);

    // An empty view state through the persistence boundary, so the assertion
    // does not depend on real jobs in the fixture backend.
    await page.evaluate(() => {
      localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({ v: 1, tabs: [], activeKey: null }));
      // The address carries the active view's hash route, which would reopen the board.
      history.replaceState(null, '', location.pathname + location.search);
    });
    await page.reload();
    await expect(page.getByTestId('app-root')).toBeVisible({ timeout: 15_000 });

    // Instead of a blank dead end the shell shows a bounded idle empty-state
    // inside the welcome screen, which offers explicit ways back in.
    await expect(page.getByTestId('studio-welcome')).toBeVisible();
    await expect(page.getByTestId('studio-empty-state')).toBeVisible();
    await expect(page.getByTestId('studio-empty-subtitle')).toHaveText('No view open.');
    await expect(page.getByTestId('studio-welcome-chat-hint'))
      .toContainText('Open project chat');
    await expect(page.getByTestId('studio-welcome-open-chat')).toBeVisible();
    await expect(page.getByTestId('studio-welcome-add-task')).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'New task', exact: true })).toHaveCount(0);
    await expect(page.getByTestId('studio-nav-overview')).toHaveAttribute('aria-current', 'page');

    // The sidebar leads straight back to the board.
    await page.getByTestId('studio-nav-taskboard').click();
    await expect.poll(() => activeViewKey(page)).toBe(ALL_BOARD_KEY);
    await expect(page.getByTestId('studio-welcome')).toBeHidden();
  });

  test('All-projects board persists across a reload', async ({ page }) => {
    await bootStudio(page);
    await expect.poll(() => activeViewKey(page)).toBe(ALL_BOARD_KEY);
    await page.reload();
    await expect(page.getByTestId('app-root')).toBeVisible({ timeout: 15_000 });
    await expect.poll(() => activeViewKey(page)).toBe(ALL_BOARD_KEY);
    await expect(page.getByTestId('studio-nav-taskboard')).toHaveAttribute('aria-current', 'page');
  });
});
