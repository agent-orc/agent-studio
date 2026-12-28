import { expect, test, type Page } from '@playwright/test';
import { PHONES, expectNoHorizontalOverflow, json, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { START, TEAM, expectOnlyListedReads, expectTouchTargets, instances, mockRound, openRound, reports } from '../helpers/morning-round';
import { mockPortraits } from '../helpers/member-portraits';

/**
 * AGT-5496: the morning round (`#/apps/morning-round/<project>/all` and
 * `/<role>`) shows six figures and six people from data Studio has, and only
 * reads. The backend is mocked and the clock stands still. Screenshots at 1440
 * and 390 px in light and dark go to `JOB_RESULTS_DIR/morning-round/`.
 */

const DESKTOP = { viewport: { width: 1440, height: 900 } };
const PHONE = { viewport: PHONES[0], hasTouch: true, isMobile: true };
const store = phoneCapture('morning-round');

async function severalProjects(page: Page, second: string): Promise<void> {
  const project = (id: string, displayName: string) => ({ id, displayName, shortCode: id, workspaceId: 'ws-default', archived: false, urls: [] });
  await page.route(/\/api\/v1\/workspaces(?:\?[^/]*)?$/, route => json(route, [{
    id: 'ws-default', displayName: 'Workspace', isDefault: true, sortOrder: 0,
    projects: [project('PROJ-001', 'Fixture Project'), project('PROJ-002', second)],
  }]));
}

async function capture(page: Page, name: string): Promise<void> {
  await page.evaluate(() => Promise.all([...document.images].map(image => image.decode())));
  await store(page, name);
}

test.use({ timezoneId: 'Europe/Berlin', locale: 'en-GB', reducedMotion: 'reduce' });

test.describe('desktop at 1440 px', () => {
  test.use(DESKTOP);

  test('six figures and six people, and each opens the page of the member', async ({ page }) => {
    const traffic = await mockRound(page);
    await openRound(page, '/#/apps/morning-round');
    await expect(page).toHaveURL(/#\/apps\/morning-round\/fixture-project\/all$/);
    await expect(page.getByTestId('morning-round-project')).toHaveText('Fixture Project');
    await expect(page.locator('[data-testid^="morning-round-figure-"]')).toHaveCount(6);
    await expect(page.locator('[data-testid^="morning-round-person-"]')).toHaveCount(6);
    const order = await page.locator('[data-testid^="morning-round-person-"]').evaluateAll(people => people.map(person => person.getAttribute('data-testid')));
    expect(order).toEqual(TEAM.map(member => `morning-round-person-${member.role}`));

    for (const member of TEAM) {
      const person = page.getByTestId(`morning-round-person-${member.role}`);
      await expect(person).toContainText(member.name);
      await expect(person).toContainText(member.says);
      const portrait = person.locator('img');
      await expect(portrait).toHaveAttribute('src', `assets/portraits/${member.role}.svg`);
      await expect.poll(() => portrait.evaluate((img: HTMLImageElement) => img.naturalWidth), 'the portrait is served').toBeGreaterThan(0);
      const figure = page.getByTestId(`morning-round-figure-${member.figure}`);
      await expect(figure.locator('.figure__value')).toHaveText(member.value);
      for (const entry of [person, figure]) {
        await entry.click();
        await expect(page).toHaveURL(new RegExp(`/fixture-project/${member.role}$`));
        await expect(page.getByTestId('morning-round-name')).toHaveText(member.name);
        await page.getByTestId('morning-round-nav-all').click();
        await expect(page.getByTestId('morning-round-begin')).toBeVisible();
      }
    }
    expectOnlyListedReads(traffic);
  });

  test('an old report shows its date and is not the text of today', async ({ page }) => {
    const traffic = await mockRound(page);
    await openRound(page);
    await expect(page.getByTestId('morning-round-person-chief-of-staff').getByTestId('morning-round-report-date')).toHaveText('Today, 06:12');
    const old = page.getByTestId('morning-round-person-review-lead');
    await expect(old.getByTestId('morning-round-report-date')).toHaveText(/^Report of Tuesday,? 22 December, 5 days old$/);
    await old.click();
    const report = page.getByTestId('morning-round-report');
    await expect(report.getByRole('heading')).toHaveText(/^Last report, Tuesday,? 22 December$/);
    await expect(report.getByTestId('morning-round-report-date')).toHaveText('5 days old');
    await expect(report.locator('.talk__sentence')).toHaveCount(0);
    expectOnlyListedReads(traffic);
  });

  test('the round walks through all six, and the entries lead to their Studio pages', async ({ page }) => {
    const traffic = await mockRound(page);
    await openRound(page);
    await page.getByTestId('morning-round-begin').click();
    const behind = page.getByTestId('morning-round-behind');
    await expect(behind.getByRole('link', { name: 'FIX-20' })).toHaveAttribute('href', /#\/tasks\/FIX-20$/);
    await expect(behind).not.toContainText('another project');
    for (const [index, member] of TEAM.entries()) {
      await expect(page.getByTestId('morning-round-name')).toHaveText(member.name);
      await expect(page.getByTestId(`morning-round-nav-${member.role}`)).toHaveAttribute('aria-current', 'page');
      await expect(page.getByTestId('sub-app-page')).toBeFocused();
      const link = await page.getByTestId('morning-round-report-link').getAttribute('href');
      expect(link).toContain(`TMI-${index + 1}`);
      expect(link).toContain(`TMR-${index + 1}`);
      if (member.name === 'Jordan') {
        await expect(page.getByTestId('morning-round-goals').getByRole('link')).toHaveAttribute('href', /#\/goals\/PROJ-001\/GOAL-1$/);
        await expect(page.getByTestId('morning-round-goals')).toContainText('1 of 4 steps');
      }
      await page.getByTestId('morning-round-next').click();
    }
    await expect(page.getByTestId('morning-round-minutes')).toBeVisible();
    await page.getByTestId('morning-round-nav-all').click();
    expectOnlyListedReads(traffic);

    // A link into Studio leaves the round, and Back returns to it.
    await page.getByTestId('morning-round-figure-questions').click();
    await page.getByTestId('morning-round-report-link').click();
    await expect(page.getByTestId('app-shell')).toBeVisible();
    await page.goBack();
    await expect(page.getByTestId('morning-round-name')).toHaveText('Rowan');
  });

  test('a role nobody holds is not staffed', async ({ page }) => {
    const traffic = await mockRound(page, ['quality-lead']);
    await openRound(page);
    const person = page.getByTestId('morning-round-person-quality-lead');
    await expect(person).toContainText('Not staffed');
    await expect(person).toContainText('Quality lead');
    await expect(person).not.toContainText('Jordan');
    await expect(page.getByTestId('morning-round-figure-bugs').locator('.figure__value')).toHaveText('4');
    await capture(page, 'not-staffed-start-1440--light');
    await person.click();
    await expect(page.getByTestId('morning-round-name')).toHaveText('Not staffed');
    await expect(page.getByTestId('morning-round-report')).toContainText('Nobody holds the role Quality lead');
    await capture(page, 'not-staffed-member-1440--light');
    expectOnlyListedReads(traffic);
  });

  test('one figure that fails says so, the others stay, and it can be read again', async ({ page }) => {
    const traffic = await mockRound(page);
    let fails = true;
    await page.route('**/api/projects/*/deploy/operations', route => fails ? route.fulfill({ status: 500, body: '' }) : route.fallback());
    await openRound(page);
    const figure = page.getByTestId('morning-round-figure-environments');
    await expect(figure.locator('.figure__value')).toHaveText('Not available');
    for (const member of TEAM.filter(row => row.figure !== 'environments')) {
      await expect(page.getByTestId(`morning-round-figure-${member.figure}`).locator('.figure__value')).toHaveText(member.value);
    }
    await expect(page.getByTestId('morning-round-person-deployment-hosting')).toContainText('Sam');
    await capture(page, 'figure-failed-1440--light');
    fails = false;
    await page.getByTestId('morning-round-retry').click();
    await expect(figure.locator('.figure__value')).toHaveText('2 of 3');
    await expect(page.getByTestId('morning-round-retry')).toHaveCount(0);
    expectOnlyListedReads({ ...traffic, errors: [] });
  });

  test('with several projects the bar has a picker', async ({ page }) => {
    const traffic = await mockRound(page);
    await severalProjects(page, 'Second Project');
    await openRound(page, '/#/apps/morning-round/fixture-project/quality-lead');
    const second = page.waitForRequest(/\/api\/projects\/Second%20Project\/bugs/);
    await page.getByTestId('morning-round-project').selectOption('second-project');
    await second;
    await expect(page).toHaveURL(/#\/apps\/morning-round\/second-project\/quality-lead$/);
    await page.goto('/#/apps/morning-round');
    await expect(page, 'the last project opens again').toHaveURL(/second-project\/all$/);
    await page.goto('/#/apps/morning-round/nope/all');
    await expect(page.getByTestId('morning-round-unknown')).toContainText('nope');
    expectOnlyListedReads(traffic);
  });
});

for (const width of [360, 768, 1024]) {
  test.describe(`long texts at ${width} px`, () => {
    test.use({ viewport: { width, height: 900 } });

    test('the picker, a long name and a long sentence stay inside the page', async ({ page }) => {
      const traffic = await mockRound(page);
      await severalProjects(page, 'International Customer Documentation Platform');
      await page.route('**/api/workspaces/*/team-members/instances?**', route => json(route,
        instances().map(instance => instance.name === 'Casey' ? { ...instance, name: 'Alexandria-Konstantinopel' } : instance)));
      await page.route('**/api/workspaces/*/team-members/reports', route => json(route,
        reports.map(report => ({ ...report, statusReason: `${report.statusReason} ${'More detail follows here. '.repeat(8)}`.trim() }))));
      for (const role of ['all', 'release-manager']) {
        await openRound(page, `/#/apps/morning-round/international-customer-documentation-platform/${role}`);
        await expectNoHorizontalOverflow(page, `${role} ${width} px`);
        await expectTouchTargets(page, `${role} ${width} px`);
        const cut = await page.locator('[data-testid="morning-round-nav-all"] .rail__word:visible, [data-testid="sub-app-state"]:visible, [data-testid="sub-app-state"] *:visible, [data-testid="sub-app-name"]')
          .evaluateAll(words => words.filter(word => word.scrollWidth > word.clientWidth + 1).map(word => word.textContent));
        expect(cut, 'no word of the bar is cut').toEqual([]);
        if (role === 'all' && width > 768) {
          const tops = await page.locator('.person__face').evaluateAll(faces => faces.map(face => Math.round(face.getBoundingClientRect().top)));
          expect(new Set(tops).size, 'the portraits stand on one line').toBe(1);
        }
        await capture(page, `long-${role === 'all' ? 'start' : 'member'}-${width}--light`);
      }
      expectOnlyListedReads(traffic);
    });
  });
}

for (const [width, options] of [[1440, DESKTOP], [390, PHONE]] as const) {
  test.describe(`screenshots at ${width} px`, () => {
    test.use(options);

    for (const theme of ['light', 'dark'] as const) {
      test(`start and member pages in ${theme}`, async ({ page }) => {
        const traffic = await mockRound(page);
        await setTheme(page, theme);
        for (const [name, role] of [['start', 'all'], ['member', 'quality-lead'], ['member-old-report', 'review-lead']]) {
          await openRound(page, `/#/apps/morning-round/fixture-project/${role}`);
          await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
          await expect(page.getByTestId(role === 'all' ? 'morning-round-begin' : `morning-round-member-${role}`)).toBeVisible();
          await expectNoHorizontalOverflow(page, `${name} ${width} px`);
          if (width === 390) await expectTouchTargets(page, name);
          await capture(page, `${name}-${width}--${theme}`);
          if (width === 390) {
            await page.getByTestId('sub-app-page').evaluate(main => main.scrollTo(0, main.scrollHeight));
            await capture(page, `${name}-end-${width}--${theme}`);
          }
        }
        expectOnlyListedReads(traffic);
      });
    }
  });
}

for (const [width, options] of [[1440, DESKTOP], [390, PHONE]] as const) {
  test.describe(`line and picture of a member at ${width} px`, () => {
    test.use(options);

    for (const theme of ['light', 'dark'] as const) {
      test(`come from the team file in ${theme}, and the others keep those of their role`, async ({ page }) => {
        const traffic = await mockRound(page);
        const portraits = await mockPortraits(page, 'ws-default');
        const line = 'Asks for the proof first, names the source of every number, and says so to colleagues.';
        const looks: Record<string, object> = {
          'quality-lead': { line, portraitUrl: portraits.first }, 'cost-controller': { portraitUrl: portraits.second },
        };
        await page.route('**/api/workspaces/*/team-members/instances?**', route => {
          expect(new URL(route.request().url()).searchParams.get('projectId')).toBe('PROJ-001');
          return json(route, instances().map(instance => ({ ...instance, presentation: looks[instance.roleId] })));
        });
        await setTheme(page, theme);
        await openRound(page);
        await expect(page.locator('html')).toHaveAttribute('data-studio-theme', theme);
        const face = (role: string) => page.getByTestId(`morning-round-person-${role}`).locator('img');
        await expect(face('quality-lead')).toHaveAttribute('src', portraits.first);
        await expect(face('cost-controller')).toHaveAttribute('src', portraits.second);
        await expect(face('review-lead')).toHaveAttribute('src', 'assets/portraits/review-lead.svg');
        await capture(page, `look-start-${width}--${theme}`);
        await openRound(page, '/#/apps/morning-round/fixture-project/quality-lead');
        await expect(page.locator('.who__line')).toHaveText(line);
        await expect(page.locator('.who__face')).toHaveAttribute('src', portraits.first);
        await expectNoHorizontalOverflow(page, `look ${width} px`);
        await capture(page, `look-member-${width}--${theme}`);
        await openRound(page, '/#/apps/morning-round/fixture-project/cost-controller');
        await expect(page.locator('.who__line')).toHaveText('Says what is measured and what is calculated.');
        expectOnlyListedReads(traffic);
      });
    }
  });
}
