import { expect, test, type Page } from '@playwright/test';
import type { ServersBrief } from '../../src/app/features/mobile/models/server-brief';
import { PHONES, boardTraffic, expectNoHorizontalOverflow, json, load, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { CODING_SERVER, NO_BACKUP, SILENT, STUDIO_SERVER, TEST_SERVER, UNMEASURED, serversOf } from '../../src/app/features/mobile/testing/server-fixtures';
import { PROJECTS, briefOf } from '../../src/app/features/mobile/testing/project-fixtures';

/**
 * AGT-5591: the servers on the phone at 390x844. All servers with their load,
 * one server with its fourteen days, and the ways there from Today and
 * Operations. The backend is mocked.
 *
 * Screenshots of every state in light and dark go to `JOB_RESULTS_DIR/mobile-servers/`.
 */

const capture = phoneCapture('mobile-servers');
const FINE = serversOf([STUDIO_SERVER, TEST_SERVER, CODING_SERVER]);
const ONE_LOOK = serversOf([NO_BACKUP, TEST_SERVER, CODING_SERVER, UNMEASURED]);

interface Backend {
  brief: ServersBrief | null;
  /** Status of the brief instead of an answer. */
  status: number;
  offline: boolean;
}

test.use({ viewport: PHONES[0], hasTouch: true, isMobile: true, reducedMotion: 'reduce', timezoneId: 'UTC' });

async function prepare(page: Page, brief: ServersBrief | null, theme: 'light' | 'dark' = 'light') {
  const boot = await mockBackend(page);
  const backend: Backend = { brief, status: 503, offline: false };
  await page.clock.install({ time: new Date('2026-12-27T09:00:00Z') });
  await setTheme(page, theme);
  await page.route('**/api/**', route => backend.offline ? route.abort('internetdisconnected') : route.fallback());
  await page.route('**/api/operator/projects/brief', route => json(route, briefOf(PROJECTS)));
  await page.route('**/api/operator/servers/brief', route => backend.offline ? route.abort('internetdisconnected')
    : backend.brief ? json(route, backend.brief) : route.fulfill({ status: backend.status, body: '' }));
  return { boot, backend };
}

const title = (page: Page) => page.getByTestId('mobile-page-title');
const rows = (page: Page) => page.getByTestId('servers-row');
const back = (page: Page) => page.getByTestId('mobile-page-back').tap();

test('all servers are fine: one sentence, three bars each and no warning', async ({ page }) => {
  const { boot } = await prepare(page, FINE);
  await load(page, '/#/m/projects');
  await page.getByTestId('projects-segment-servers').tap();
  await expect(page).toHaveURL(/#\/m\/projects\/servers$/);
  await expect(title(page)).toHaveText('Projects');
  await expect(page.getByText('All three servers are fine.')).toBeVisible();
  await expect(page.getByTestId('servers-age')).toHaveText('Updated just now.');
  await expect(page.getByTestId('mobile-tab-projects')).toHaveAttribute('aria-current', 'page');
  await expect(page.getByTestId('projects-segment-servers')).toHaveAttribute('aria-pressed', 'true');
  await expect(rows(page).getByRole('img', { name: 'Fine' })).toHaveCount(3);
  await expect(rows(page).nth(2)).toContainText(/Workshop\s*Coding work of the agents and checks of finished work\s*Processor\s*82%\s*Memory\s*58%\s*Disk\s*47%/);
  await expect(page.getByTestId('servers-sentence')).toHaveText([
    'At this pace the disk is 90 percent full in five weeks.', 'Nothing needs a look here.', 'Six cards run here. There is room for four more.',
  ]);
  await expect(page.locator('.m-look')).toHaveCount(0);
  for (const control of [page.getByTestId('projects-segment-projects'), page.getByTestId('projects-segment-servers'), rows(page).first()])
    expect((await control.boundingBox())!.height, 'a 48 px touch target').toBeGreaterThanOrEqual(48);
  await expectNoHorizontalOverflow(page, 'all fine');
  await page.getByTestId('projects-segment-projects').tap();
  await expect(page.getByTestId('projects-row')).toHaveCount(5);
  expect(boardTraffic(boot)).toEqual([]);
  expect(boot.errors).toEqual([]);
});

test('one warning: it comes first, and its page shows why', async ({ page }) => {
  const { boot } = await prepare(page, ONE_LOOK);
  await load(page, '/#/m/projects/servers');
  await expect(page.getByText('One of four servers needs a look.')).toBeVisible();
  await expect(rows(page).first().getByRole('img')).toHaveAccessibleName('Needs a look');
  await expect(rows(page).first().getByTestId('servers-sentence')).toHaveText('No backup since 22 December.');
  await rows(page).first().getByRole('link').tap();

  await expect(page).toHaveURL(/#\/m\/server\/studio$/);
  await expect(title(page)).toHaveText('Studio server');
  await expect(page.getByTestId('mobile-tabs')).toHaveCount(0);
  await expect(page.getByTestId('server-state')).toHaveText(/Needs a look\s*No backup since 22 December\.\s*Last reading: today, 08:58/);
  await expect(page.getByTestId('server-processor').getByTestId('line-chart-reading')).toHaveText(/34 %\s*27 Dec\s*Target under 90 %/);
  const disk = page.getByTestId('server-disk');
  await expect(disk.getByTestId('line-chart-week')).toHaveCount(14);
  await expect(disk).toContainText('At this pace the disk is 90 percent full in five weeks.');
  await expect(disk.locator('.m-ends')).toHaveText(/14 Dec\s*27 Dec/);
  await disk.getByTestId('line-chart-week').first().tap();
  await expect(disk.getByTestId('line-chart-reading')).toContainText(/64 %\s*14 Dec/);
  expect((await disk.getByTestId('line-chart-week').first().boundingBox())!.height).toBeGreaterThanOrEqual(48);
  await expect(page.getByTestId('server-backup')).toHaveText(/Last backup\s*Tuesday, 02:10/);
  await expect(page.getByTestId('server-no-cards')).toHaveText('No card runs here right now.');
  await expectNoHorizontalOverflow(page, 'one server');
  await back(page);
  await expect(page).toHaveURL(/#\/m\/projects\/servers$/);
  expect(boot.errors).toEqual([]);
});

test('a server lists its running cards by title and links to them', async ({ page }) => {
  await prepare(page, FINE);
  await load(page, '/#/m/server/coding');
  const cards = page.getByTestId('server-cards').getByRole('link');
  await expect(cards).toHaveText(['See every server on the phone', 'Find a document by its title', 'Send a message when a backup fails']);
  await expect(cards.first()).toHaveAttribute('href', '#/m/card/FIX-1');
  await expect(page.getByTestId('server-places')).toHaveText('And 3 more. There is room for four more.');
  await expect(page.getByTestId('server-backup')).toContainText('Not needed.');
  await expect(page.getByTestId('mobile-page-server')).not.toContainText('FIX-');
  await back(page);
  await expect(page, 'the list stands above a server that was opened directly').toHaveURL(/#\/m\/projects\/servers$/);
});

test('a server without a reading says that nobody measures it', async ({ page }) => {
  const { boot } = await prepare(page, serversOf([CODING_SERVER, UNMEASURED]));
  await load(page, '/#/m/projects/servers');
  await expect(page.getByText('No server needs a look. One of two is not measured.')).toBeVisible();
  const row = rows(page).nth(1);
  await expect(row.getByRole('img')).toHaveAccessibleName('Not measured');
  await expect(row).toContainText(/Processor\s*Not measured\s*Memory\s*Not measured\s*Disk\s*Not measured\s*Nobody measures this server yet\./);
  await expect(row.locator('.m-meter')).toHaveCount(0);
  await row.getByRole('link').tap();
  await expect(page.getByTestId('server-state')).toHaveText(/Not measured\s*Nobody measures this server yet\.\s*There is no reading yet\./);
  await expect(page.getByTestId('line-chart-reading')).toHaveText([/^\s*Not measured\s*$/, /^\s*Not measured\s*$/, /^\s*Not measured\s*$/]);
  await expect(page.getByTestId('line-chart-line')).toHaveCount(0);
  expect(boot.errors).toEqual([]);
});

test('without a connection the last answer stays, and a refusal removes it', async ({ page }) => {
  const { backend } = await prepare(page, ONE_LOOK);
  await load(page, '/#/m/projects/servers');
  await expect(rows(page)).toHaveCount(4);
  backend.brief = null;
  await page.reload();
  await expect(rows(page)).toHaveCount(4);
  await expect(page.getByTestId('servers-age')).toContainText('Could not refresh. This is from');
  await load(page, '/#/m/server/gone');
  await expect(page.getByRole('button', { name: 'Try again' })).toBeVisible();
  backend.status = 403;
  await page.getByRole('button', { name: 'Try again' }).tap();
  await expect(page.getByText('You cannot see the servers here.')).toBeVisible();
  await load(page, '/#/m/projects/servers');
  await expect(rows(page)).toHaveCount(0);
  backend.brief = ONE_LOOK;
  await load(page, '/#/m/server/gone');
  await expect(page.getByText('This server does not exist any more.')).toBeVisible();
  backend.brief = serversOf([], { restricted: true });
  await load(page, '/#/m/projects/servers');
  await expect(page.getByText('You cannot see the servers here.')).toBeVisible();
});

test('Today and Operations lead to the servers', async ({ page }) => {
  const { boot } = await prepare(page, ONE_LOOK);
  await load(page, '/#/m/today');
  await expect(page.getByTestId('today-tile-servers')).toHaveText(/Servers\s*1 of 4\s*needs a look/);
  await page.getByTestId('today-tile-servers').tap();
  await expect(page).toHaveURL(/#\/m\/projects\/servers$/);
  await load(page, '/#/m/now');
  const technology = page.getByTestId('mobile-now-technology');
  await expect(technology).toContainText(/Servers\s*One of four servers needs a look\./);
  await expect(technology.getByRole('link')).toHaveText(['Websites', 'Studio', 'Servers']);
  await technology.getByRole('link', { name: 'Servers' }).tap();
  await expect(rows(page)).toHaveCount(4);
  expect(boot.errors).toEqual([]);
});

test('the pages fit a phone of 360 px', async ({ page }) => {
  await prepare(page, serversOf([SILENT, ...ONE_LOOK.servers]));
  await page.setViewportSize(PHONES[1]);
  for (const address of ['projects/servers', 'server/silent', 'server/coding', 'server/old', 'today', 'now']) {
    await load(page, `/#/m/${address}`);
    await expect(title(page)).toBeVisible();
    await expectNoHorizontalOverflow(page, address);
  }
});

for (const theme of ['light', 'dark'] as const) {
  test(`every state in ${theme}`, async ({ page }) => {
    const { backend } = await prepare(page, FINE, theme);
    const show = async (address: string, name: string, brief: ServersBrief | null = backend.brief) => {
      backend.brief = brief;
      await load(page, `/#/m/${address}`);
      await expect(title(page)).toBeVisible();
      await page.waitForLoadState('networkidle');
      await capture(page, `${name}-${theme}`);
    };
    const scrolled = async (target: string, name: string) => {
      await page.getByTestId(target).evaluate(element => element.scrollIntoView({ block: 'start' }));
      await capture(page, `${name}-${theme}`);
    };
    await show('projects/servers', 'list-fine');
    await show('projects/servers', 'list-one-warning', ONE_LOOK);
    await show('projects/servers', 'list-not-measured', serversOf([SILENT, UNMEASURED]));
    await show('projects', 'projects', ONE_LOOK);
    await show('server/studio', 'server-warning');
    await scrolled('server-disk', 'server-warning-end');
    await show('server/studio', 'server-fine', FINE);
    await show('server/coding', 'server-cards');
    await scrolled('server-disk', 'server-cards-end');
    await show('server/old', 'server-not-measured', ONE_LOOK);
    await show('server/silent', 'server-silent', serversOf([SILENT]));
    await show('today', 'today', ONE_LOOK);
    await scrolled('today-tile-build', 'today-numbers');
    await show('now', 'operations');
    await show('projects/servers', 'list-refused', serversOf([], { restricted: true }));
  });
}
