import { expect, test } from '@playwright/test';
import { openChatSessions, viewTitle } from '../helpers/studio-nav';

/**
 * AGT-5019: every hash route of core/navigation/studio-route.ts from before the
 * Increment 3 shell still opens its view, now under the sidebar item that owns
 * it. Runs on the isolated demo stack (`npm run e2e` selects the demo profile
 * for this file): Demo App is PROJ-001 (slug demo-app) with the export-retention
 * Dossier and the Ready card DEMO-3.
 */
interface RouteCase {
  readonly hash: string;
  /** Sidebar item that owns the view. */
  readonly item: string;
  /** Text the view bar names the view with. */
  readonly title: RegExp;
  /** Canonical hash after a retired alias redirects. */
  readonly canonical?: string;
}

const PROJECT = 'PROJ-001';
const ROUTES: readonly RouteCase[] = [
  { hash: '#/board', item: 'taskboard', title: /^Taskboard$/ },
  { hash: '#/decision-desk', item: 'decisions', title: /Decisions/ },
  // AGT-5020: the Work area views and the Decisions tabs.
  { hash: '#/overview', item: 'overview', title: /Overview/ },
  { hash: '#/projects', item: 'projects', title: /Projects/ },
  { hash: '#/decisions', item: 'decisions', title: /Decisions/ },
  { hash: '#/decisions/log', item: 'decisions', title: /Decisions/ },
  { hash: '#/decisions/changes', item: 'decisions', title: /Decisions/ },
  { hash: '#/decisions/activity', item: 'decisions', title: /Decisions/ },
  { hash: '#/decisions/DEC-AGT-1', item: 'decisions', title: /DEC-AGT-1/ },
  { hash: '#/feed', item: 'overview', title: /Activity across projects/ },
  { hash: '#/chat-history', item: 'overview', title: /Chat sessions/, canonical: '#/chats' },
  { hash: '#/epics', item: 'documents', title: /Documents/, canonical: '#/workbenches' },
  { hash: '#/graph', item: 'insights', title: /Graph/ },
  { hash: '#/workbenches', item: 'documents', title: /Documents/ },
  { hash: '#/workspace/deployments', item: 'delivery', title: /Deployment dashboard/ },
  // AGT-5023: the Run pages, a hash route per tab; the area route names its first tab.
  { hash: '#/development', item: 'development', title: /Development/ },
  { hash: '#/development/completed', item: 'development', title: /Development/ },
  { hash: '#/development/hosts', item: 'development', title: /Development/ },
  { hash: '#/development/usage', item: 'development', title: /Development/ },
  { hash: '#/delivery', item: 'delivery', title: /Delivery/ },
  { hash: '#/delivery/environments', item: 'delivery', title: /Delivery/, canonical: '#/delivery' },
  { hash: '#/delivery/studio-version', item: 'delivery', title: /Delivery/ },
  { hash: '#/delivery/flow', item: 'delivery', title: /Delivery/ },
  { hash: '#/delivery/history', item: 'delivery', title: /Delivery/ },
  { hash: '#/operations', item: 'operations', title: /Operations/ },
  { hash: '#/operations/monitoring', item: 'operations', title: /Operations/ },
  { hash: '#/operations/backups', item: 'operations', title: /Operations/ },
  { hash: '#/workspace/team', item: 'team', title: /Team/ },
  { hash: `#/workspace/team/goals:${PROJECT}`, item: 'goals', title: /Goals/ },
  { hash: '#/workspace/operations/structure', item: 'operations', title: /Structure/ },
  { hash: '#/tasks/DEMO-3', item: 'taskboard', title: /Update the accessibility test baseline/ },
  { hash: '#/workspace/settings', item: 'settings', title: /Workspace settings/ },
  // AGT-5022: the overlay routes forward to the Users, Installation and Instructions pages.
  { hash: '#/workspace/settings/access', item: 'users', title: /Users/, canonical: '#/users' },
  { hash: '#/workspace/settings/first-run', item: 'installation', title: /Installation/, canonical: '#/installation/setup' },
  { hash: '#/workspace/settings/prompts', item: 'instructions', title: /Instructions/, canonical: '#/instructions' },
  { hash: '#/users', item: 'users', title: /Users/ },
  { hash: '#/installation', item: 'installation', title: /Installation/ },
  { hash: '#/instructions', item: 'instructions', title: /Instructions/ },
  { hash: '#/settings', item: 'settings', title: /Workspace settings/, canonical: '#/workspace/settings' },
  { hash: '#/workspace/settings/appearance', item: 'settings', title: /Workspace settings/ },
  { hash: '#/workspace/settings/tokens/analysis', item: 'settings', title: /Workspace settings/ },
  { hash: '#/magazine/installation', item: 'overview', title: /Magazine/ },
  { hash: `#/projects/${PROJECT}/board`, item: 'taskboard', title: /^Taskboard$/ },
  { hash: `#/projects/${PROJECT}/epics`, item: 'documents', title: /Documents/ },
  { hash: `#/projects/${PROJECT}/graph`, item: 'insights', title: /Graph/ },
  { hash: `#/projects/${PROJECT}/workbenches`, item: 'documents', title: /Documents/ },
  { hash: `#/projects/${PROJECT}/workbenches/export-retention`, item: 'documents', title: /./ },
  { hash: `#/projects/${PROJECT}/releases/latest`, item: 'delivery', title: /Releases/ },
  { hash: `#/projects/${PROJECT}`, item: 'projects', title: /Deck/ },
  { hash: `#/projects/${PROJECT}/wiki`, item: 'wiki', title: /Wiki/ },
  { hash: `#/projects/${PROJECT}/git`, item: 'development', title: /Git View/ },
  { hash: `#/projects/${PROJECT}/settings`, item: 'projects', title: /Settings/ },
  // The app writes this route with the project slug (studioRouteForTab).
  { hash: '#/projects/demo-app/operations/structure', item: 'operations', title: /Structure/ },
];

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(120_000);

test.beforeEach(async ({ page }) => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  await page.setViewportSize({ width: 1440, height: 900 });
});

for (const route of ROUTES) {
  test(`opens ${route.hash} as its view`, async ({ page }) => {
    await page.goto(`/${route.hash}`);
    await expect(page.getByTestId('studio-sidebar')).toBeVisible({ timeout: 30_000 });
    await expect(page.getByTestId(`studio-nav-${route.item}`)).toHaveAttribute('aria-current', 'page', { timeout: 20_000 });
    await expect(page.getByTestId('studio-view-title')).toContainText(route.title);
    await expect(page.getByText('No task selected')).toHaveCount(0);
    if (route.canonical) await expect.poll(() => new URL(page.url()).hash).toBe(route.canonical);
  });
}

test('keeps Back and Forward between views opened from the sidebar', async ({ page }) => {
  await page.goto('/#/board');
  await expect(page.getByTestId('studio-nav-taskboard')).toHaveAttribute('aria-current', 'page', { timeout: 30_000 });
  await page.getByTestId('studio-nav-delivery').click();
  await expect.poll(() => new URL(page.url()).hash).toBe('#/delivery');
  await page.getByTestId('studio-nav-decisions').click();
  await expect.poll(() => new URL(page.url()).hash).toBe('#/decisions');

  await page.goBack();
  await expect(page.getByTestId('studio-nav-delivery')).toHaveAttribute('aria-current', 'page');
  await page.goBack();
  await expect(page.getByTestId('studio-nav-taskboard')).toHaveAttribute('aria-current', 'page');
  await page.goForward();
  await expect(page.getByTestId('studio-nav-delivery')).toHaveAttribute('aria-current', 'page');
});

test('reaches the chat sessions of the retired Chats panel from the Overview area', async ({ page }) => {
  await page.goto('/#/board');
  await expect(page.getByTestId('studio-nav-taskboard')).toHaveAttribute('aria-current', 'page', { timeout: 30_000 });
  await openChatSessions(page);
  await expect(viewTitle(page)).toContainText('Chat sessions');
  await expect.poll(() => new URL(page.url()).hash).toBe('#/chats');
  await expect(page.getByTestId('studio-nav-overview')).toHaveAttribute('aria-current', 'page');
});
