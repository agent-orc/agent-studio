import { expect, test, type Page } from '@playwright/test';
import { mockPortraits } from '../helpers/member-portraits';
import { PHONES, expectNoHorizontalOverflow, json, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { MANIFEST, expectTouchTargets, instances, mockRound, unlisted } from '../helpers/morning-round';
import { mockSetup, runOf, type SetupBackend } from '../helpers/morning-round-setup';

/**
 * AGT-5610: "Schedule and skills" of the morning round. The backend is mocked,
 * stores what the page sends, and the clock stands at 09:10. Screenshots at
 * 1440 and 390 px in light and dark go to `JOB_RESULTS_DIR/morning-round-setup/`.
 */

const SETUP = '/#/apps/morning-round/setup';
const TABLE = '[data-testid="round-setup-earlier-scroll"]';
const store = phoneCapture('morning-round-setup');

async function open(page: Page, address = SETUP): Promise<void> {
  await page.goto(address);
  await expect(page.getByTestId('round-setup')).toBeVisible();
  await expect(page.locator('[aria-busy="true"]')).toHaveCount(0);
}

function expectListed({ traffic }: SetupBackend): void {
  expect(unlisted(traffic, [...MANIFEST.reads, ...MANIFEST.actions]), 'every request is in the manifest').toEqual([]);
  expect(traffic.errors).toEqual([]);
}

/** The frame scrolls inside itself, so a screenshot of everything needs a window as high as the page. */
async function captureWhole(page: Page, name: string): Promise<void> {
  const { width, height } = page.viewportSize()!;
  const more = await page.getByTestId('sub-app-page').evaluate(area => area.scrollHeight - area.clientHeight);
  await page.setViewportSize({ width, height: height + more });
  await page.evaluate(() => Promise.all([...document.images].map(image => image.decode())));
  await store(page, name);
  await page.setViewportSize({ width, height });
}

test.use({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });

test.describe('desktop at 1440 px', () => {
  test.use({ viewport: { width: 1440, height: 900 } });

  test('every setting is saved at once, and a refused one goes back', async ({ page }) => {
    const backend = await mockSetup(page);
    await open(page);
    const next = page.getByTestId('round-setup-next');
    await expect(next).toHaveText('Next run tomorrow, 07:00');
    await expect(page.getByTestId('round-setup-tokens')).toContainText('Weekly tokens left');
    await expect(page.getByTestId('round-setup-tokens')).toContainText('122,000');
    await page.getByTestId('round-setup-start-08').click();
    await expect(next).toHaveText('Next run tomorrow, 08:00');
    await page.getByTestId('round-setup-days-all').click();
    await expect(page.getByTestId('round-setup-days-all')).toHaveAttribute('aria-pressed', 'true');
    await page.getByTestId('round-setup-off').click();
    await expect(next).toHaveText('The round does not start by itself.');
    expect(backend.writes.map(write => write.body)).toEqual([
      { enabled: true, days: 'working', start: '08:00' }, { enabled: true, days: 'all', start: '08:00' }, { enabled: false, days: 'all', start: '08:00' },
    ]);

    await page.route('**/morning-round/settings', route => route.request().method() === 'PUT'
      ? route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ error: 'The stored morning round cannot be read.' }) }) : route.fallback());
    await page.getByTestId('round-setup-on').click();
    await expect(page.getByTestId('round-setup-schedule-error')).toHaveText('The stored morning round cannot be read.');
    await expect(page.getByTestId('round-setup-off')).toHaveAttribute('aria-pressed', 'true');
    expectListed(backend);
  });

  test('the run of today shows who wrote when, and why a member did not', async ({ page }) => {
    const backend = await mockSetup(page);
    await open(page);
    const today = page.getByTestId('round-setup-today');
    await expect(today).toContainText('Started by the schedule at 07:00.');
    await expect(today.getByRole('listitem')).toHaveCount(6);
    const jordan = page.getByTestId('round-setup-run-TMI-4');
    await expect(jordan).toContainText('Jordan');
    await expect(jordan).toContainText('11 min');
    await expect(jordan).toContainText('15k');
    await expect(page.getByTestId('round-setup-run-TMI-3').getByTestId('round-setup-reason')).toHaveText('No host could take the session in time.');
    const earlier = page.getByTestId('round-setup-earlier').getByRole('row');
    await expect(earlier).toHaveCount(8);
    await expect(earlier.nth(1)).toContainText('5 of 6');
    await expect(earlier.nth(2)).toContainText('Alex');
    await expect(earlier.nth(5)).toContainText('Riley (Review): The text did not pass the check.');
    expectListed(backend);
  });

  test('a member with an own picture shows it, and the others keep the drawing of their role', async ({ page }) => {
    const backend = await mockSetup(page);
    const { first } = await mockPortraits(page, 'ws-default');
    await page.route('**/api/workspaces/*/team-members/instances?**', route => json(route, instances()
      .map(instance => instance.roleId === 'quality-lead' ? { ...instance, presentation: { portraitUrl: first } } : instance)));
    await open(page);
    for (const place of ['run-TMI-4', 'skill-quality-lead']) await expect(page.getByTestId(`round-setup-${place}`).locator('img')).toHaveAttribute('src', first);
    for (const place of ['run-TMI-5', 'skill-review-lead']) {
      await expect(page.getByTestId(`round-setup-${place}`).locator('img')).toHaveAttribute('src', 'assets/portraits/review-lead.svg');
    }
    await captureWhole(page, 'own-picture-1440--light');
    expectListed(backend);
  });

  test('a member writes again when enough tokens are left', async ({ page }) => {
    const backend = await mockSetup(page);
    await open(page);
    await page.getByTestId('round-setup-again-TMI-4').click();
    await expect(page.getByTestId('round-setup-writes-TMI-4')).toHaveText('Writing');
    expect(backend.writes).toEqual([{ method: 'POST', path: '/api/projects/Fixture%20Project/morning-round/runs', body: { scope: 'members', instanceIds: ['TMI-4'] } }]);
    await expect(page.getByTestId('round-setup-today').getByRole('listitem')).toHaveCount(6);

    // The page follows the run until it is finished.
    backend.runs = [{ ...runOf('again', '2026-12-28T08:02:00Z', { only: 'quality-lead', by: 'Alex' }) }, ...backend.runs.slice(1)];
    backend.settings.memberBudgets[3].tokensLeft -= 15_000;
    await expect(page.getByTestId('round-setup-run-TMI-4')).toContainText('Again 09:13, 15k', { timeout: 15_000 });
    await expect(page.getByTestId('round-setup-tokens')).toContainText('87,000');
    expectListed(backend);
  });

  test('without enough tokens the Owner decides, and any other refusal stands next to the button', async ({ page }) => {
    const backend = await mockSetup(page);
    backend.settings.memberBudgets[1].tokensLeft = 5_000;
    await open(page);
    const again = page.getByTestId('round-setup-again-TMI-2');
    const dialog = page.getByTestId('round-setup-over');
    await again.click();
    await expect(dialog).toContainText('Casey needs about 13,500 tokens to write again. 5,000 are left this week.');
    await expect(dialog).toContainText('exceed the budget by 8,500 tokens.');
    await store(page, 'confirm-1440--light');
    await page.getByTestId('round-setup-over-cancel').click();
    await expect(dialog).toHaveCount(0);
    expect(backend.writes).toHaveLength(1);
    await again.click();
    await page.getByTestId('round-setup-over-allow').click();
    await expect(page.getByTestId('round-setup-writes-TMI-2')).toBeVisible();
    expect(backend.writes.at(-1)!.body).toEqual({ scope: 'members', instanceIds: ['TMI-2'], allowOverLimit: true });

    const refuse = (status: number, body: object) => page.route('**/morning-round/runs', route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) }));
    const other = page.getByTestId('round-setup-run-TMI-6');
    await refuse(409, { errorCode: 'switched-off', error: 'The morning round of this project is switched off.' });
    await page.getByTestId('round-setup-again-TMI-6').click();
    await expect(other.getByTestId('round-setup-refused')).toHaveText('The morning round of this project is switched off.');
    await refuse(409, { errorCode: 'run-active', error: 'A run of this project is not finished yet.', runId: 'again' });
    await page.getByTestId('round-setup-again-TMI-6').click();
    await expect(other.getByTestId('round-setup-refused')).toHaveText('A run of this project is not finished yet.');
    await refuse(503, { errorCode: 'studio-starting', error: 'Studio is still loading the cards. Try again in a minute.' });
    await page.getByTestId('round-setup-again-TMI-6').click();
    await expect(other.getByTestId('round-setup-refused')).toHaveText('Studio is still loading the cards. Try again in a minute.');
    await refuse(409, { errorCode: 'nothing-to-run', error: 'No member has something new to write.' });
    await page.getByTestId('round-setup-again-TMI-6').click();
    await expect(other.getByTestId('round-setup-refused')).toHaveText('No member has something new to write.');
    expectListed(backend);
  });

  test('a chip opens its skill below, and Back returns', async ({ page }) => {
    const backend = await mockSetup(page);
    await open(page);
    const name = page.getByTestId('round-setup-skill-name');
    await expect(name).toHaveText('morning-round');
    await page.getByTestId('round-setup-chip-TMI-4-quality-report').click();
    await expect(page).toHaveURL(/#\/apps\/morning-round\/setup\/quality-lead$/);
    await expect(name).toHaveText('quality-report');
    await expect(name).toBeInViewport();
    await expect(name).toBeFocused();
    const detail = page.getByTestId('round-setup-skill');
    for (const text of ['1.4', /Changed Tuesday,? 22 December by Robin/, 'Shows which proof is missing', '.agents/skills/quality-report/SKILL.md']) await expect(detail).toContainText(text);
    await expect(detail.locator('ol > li')).toHaveCount(4);
    // The same chip again brings the skill back into view.
    await page.getByTestId('round-setup-chip-TMI-4-quality-report').click();
    await expect(name).toBeInViewport();
    await page.goBack();
    await expect(name).toHaveText('morning-round');
    await page.goto(`${SETUP}/cost-controller`);
    await expect(name).toHaveText('quota-report');
    expectListed(backend);
  });

  test('one widget stands on the overview, and the last one of the report stays', async ({ page }) => {
    const backend = await mockSetup(page);
    await open(page, `${SETUP}/quality-lead`);
    const overview = (id: string) => page.getByTestId(`round-setup-overview-${id}`);
    const report = (id: string) => page.getByTestId(`round-setup-report-${id}`);
    await expect(overview('grid')).toBeChecked();
    await overview('columns').check();
    await expect(overview('grid')).not.toBeChecked();
    await report('runs').uncheck();
    await expect(report('grid')).toBeChecked();
    await expect(report('grid')).toBeDisabled();
    await expect(page.getByTestId('round-setup-report-rule')).toHaveText('The report keeps at least one widget.');
    for (const id of ['line', 'columns', 'bars']) await report(id).check();
    await expect(report('meter')).toBeDisabled();
    await expect.poll(() => backend.writes.at(-1)).toEqual({
      method: 'PUT', path: '/api/projects/Fixture%20Project/morning-round/board/quality-lead/choice', body: { overview: 'columns', report: ['grid', 'columns', 'bars', 'line'] },
    });
    await expect(page.getByTestId('round-setup-report-link')).toHaveAttribute('href', /#\/apps\/morning-round\/fixture-project\/quality-lead$/);
    await expect(page.getByTestId('round-setup-look-link')).toHaveAttribute('href', /#\/workspace\/team\/TMI-4/);
    await page.reload();
    await expect(overview('columns')).toBeChecked();
    expectListed(backend);
  });

  test('a suggestion creates one card, and its key is shown', async ({ page }) => {
    const backend = await mockSetup(page);
    await open(page, `${SETUP}/quality-lead`);
    await page.getByTestId('round-setup-suggest').click();
    const text = page.getByTestId('round-wish-text');
    await expect(text).toBeFocused();
    await text.pressSequentially('Name the flaky tests first.');
    await expect(text).toHaveValue('Name the flaky tests first.');
    await store(page, 'suggest-1440--light');
    await page.getByTestId('round-wish-send').dblclick();
    await expect(page.getByTestId('round-wish-created')).toContainText('FIX-40');
    const cards = backend.writes.filter(write => write.path === '/api/tasks');
    expect(cards).toHaveLength(1);
    expect(cards[0].body).toMatchObject({ title: 'Morning round: change the skill quality-report', targetState: '0-backlog', watchPath: 'PROJ-001' });
    const prompt = (cards[0].body as { promptMarkdown: string }).promptMarkdown;
    for (const part of ['quality-report', 'Name the flaky tests first.', 'A trial report comes before the change counts.']) expect(prompt).toContain(part);
    await page.getByTestId('round-wish-done').click();

    await page.getByTestId('round-setup-ask-widget').click();
    await expect(page.getByTestId('round-wish').getByLabel('What should the widget show?')).toBeFocused();
    await page.getByTestId('round-wish-text').fill('Tests per day');
    await page.getByTestId('round-wish-send').click();
    await expect(page.getByTestId('round-wish-created')).toBeVisible();
    expect((backend.writes.at(-1)!.body as { promptMarkdown: string }).promptMarkdown).toContain('Jordan, Quality lead');
    expectListed(backend);
  });

  test('a route this version does not have costs one card only', async ({ page }) => {
    await mockSetup(page);
    for (const part of ['runs?limit=20', 'board']) await page.route(`**/morning-round/${part}`, route => route.fulfill({ status: 404, body: '' }));
    await open(page, `${SETUP}/quality-lead`);
    for (const id of ['today', 'earlier', 'widgets-quality-lead']) await expect(page.getByTestId(`round-setup-${id}`)).toContainText('Not available in this version');
    await expect(page.getByTestId('round-setup-next')).toHaveText('Next run tomorrow, 07:00');
    await expect(page.getByTestId('round-setup-skill-name')).toHaveText('quality-report');
    await captureWhole(page, 'not-available-1440--light');
  });

  test('the general settings of the project lead to the page', async ({ page }) => {
    await mockSetup(page);
    await page.goto('/#/projects/fixture-project/settings/general');
    const row = page.getByTestId('project-settings-morning-round');
    await expect(row).toContainText('On, next run tomorrow, 07:00');
    await row.scrollIntoViewIfNeeded();
    await store(page, 'settings-row-1440--light');
    await row.click();
    await expect(page.getByTestId('round-setup')).toBeVisible();
    await expect(page).toHaveURL(/#\/apps\/morning-round\/setup$/);
  });
});

test('a person who is not the Owner gets the message, and nothing is read', async ({ page }) => {
  const traffic = await mockRound(page);
  const user = { id: 'u-2', username: 'casey', displayName: 'Casey', role: 'operator', projects: ['PROJ-001'], disabled: false, mustChangePassword: false };
  for (const path of ['**/api/auth/status', '**/api/v1/studio/auth/status']) {
    await page.route(path, route => json(route, { profile: 'networked', bootstrapRequired: false, authenticated: true, user }));
  }
  for (const address of [SETUP, '/#/apps/morning-round/fixture-project/setup/quality-lead']) {
    await page.goto(address);
    await expect(page.getByTestId('morning-round-owner-only')).toHaveText('Only the Owner can open this page');
    await expect(page.getByTestId('round-setup')).toHaveCount(0);
  }
  await page.waitForLoadState('networkidle');
  // The frame of every sub-app reads the review dates itself; the setup page reads nothing.
  const sentByPage = traffic.sent.filter(({ method, path }) => !(method === 'GET' && path === '/api/operator/sub-apps/reviews'));
  expect(sentByPage.filter(request => /\/projects|\/workspaces|\/operator\/|\/usage\//.test(request.path))).toEqual([]);
});

for (const theme of ['light', 'dark'] as const) {
  test(`the whole page at 1440 and 390 px, ${theme}`, async ({ browser }) => {
    for (const [width, options] of [[1440, { viewport: { width: 1440, height: 900 } }], [390, { viewport: PHONES[0], hasTouch: true, isMobile: true }]] as const) {
      const context = await browser.newContext({ ...options, timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });
      const page = await context.newPage();
      await setTheme(page, theme);
      const backend = await mockSetup(page);
      for (const [name, address] of [['shared', SETUP], ['quality-lead', `${SETUP}/quality-lead`]] as const) {
        await open(page, address);
        await expectNoHorizontalOverflow(page, `${name} at ${width} px`, TABLE);
        if (width === 390) await expectTouchTargets(page, name);
        await captureWhole(page, `${name}-${width}--${theme}`);
        if (name === 'shared') {
          backend.settings.memberBudgets[1].tokensLeft = 5_000;
          await page.getByTestId('round-setup-again-TMI-2').click();
          const confirm = page.getByTestId('round-setup-over');
          await expect(confirm).toContainText('8,500 tokens');
          await expectNoHorizontalOverflow(page, 'Confirm the weekly exception', TABLE);
          const errors = (await page.consoleMessages()).filter(message => message.type() === 'error');
          // The expected 409 for this write opens the confirmation dialog.
          expect(errors.filter(message => !message.text().includes('409') || !message.location().url.endsWith('/morning-round/runs'))).toEqual([]);
          await store(page, `confirm-${width}--${theme}`);
          await page.getByTestId('round-setup-over-cancel').click();
          await expect(confirm).toHaveCount(0);
          backend.settings.memberBudgets[1].tokensLeft = 122_000;
        }
      }
      if (width === 390) {
        const table = page.locator(TABLE);
        expect(await table.evaluate(area => area.scrollWidth > area.clientWidth), 'the table scrolls inside itself').toBe(true);
      }
      expectListed(backend);
      await context.close();
    }
  });
}
