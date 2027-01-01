import { expect, test, type Page } from '@playwright/test';
import type { BriefProject, ProjectsBrief } from '../../src/app/features/mobile/models/project-brief';
import { PHONES, boardTraffic, expectFixedHeadingFits, expectNoHorizontalOverflow, json, load, mockBackend, phoneCapture, setTheme } from '../helpers/mobile-phone';
import { NOTES, PRICES, PROJECTS, WELL, briefOf, projectOf, withMeasure } from '../../src/app/features/mobile/testing/project-fixtures';

/**
 * AGT-5590: the projects on the phone at 390x844. All projects with one sign
 * each, one stage over all of them, one project, one stage of it, the choice of
 * the measure of success, and the numbers on Today. The backend is mocked.
 *
 * Screenshots of every state in light and dark go to `JOB_RESULTS_DIR/mobile-projects/`.
 */

const capture = phoneCapture('mobile-projects');
const NOW = new Date('2026-12-28T09:00:00Z');
const GOAL = { key: 'FIX-G1', type: 'outcome', state: 'active', title: 'A new version every day' };

interface Backend {
  brief: ProjectsBrief | null;
  /** Status of the brief instead of an answer. */
  status: number;
  goals: object[];
  offline: boolean;
  /** Status of the answer to a choice; 200 stores it. */
  chooseStatus: number;
  chosen: unknown[];
}

test.use({ viewport: PHONES[0], hasTouch: true, isMobile: true, reducedMotion: 'reduce', timezoneId: 'UTC' });

async function prepare(page: Page, projects: readonly BriefProject[] = PROJECTS, theme: 'light' | 'dark' = 'light') {
  const boot = await mockBackend(page);
  const backend: Backend = { brief: briefOf(projects), status: 503, goals: [GOAL], offline: false, chooseStatus: 200, chosen: [] };
  await page.clock.install({ time: NOW });
  await setTheme(page, theme);
  await page.route('**/api/**', route => backend.offline ? route.abort('internetdisconnected') : route.fallback());
  await page.route('**/api/operator/projects/brief', route => backend.offline ? route.abort('internetdisconnected')
    : backend.brief ? json(route, backend.brief) : route.fulfill({ status: backend.status, body: '' }));
  await page.route(/\/api\/projects\/[^/]+\/goals$/, route => backend.offline ? route.abort('internetdisconnected')
    : json(route, { projectName: 'Fixture', folder: '', count: backend.goals.length, items: backend.goals, invalid: [] }));
  await page.route(/\/api\/projects\/[^/]+\/success-measure$/, route => {
    if (backend.offline) return route.abort('internetdisconnected');
    if (backend.chooseStatus !== 200) return route.fulfill({ status: backend.chooseStatus, json: { error: 'refused' } });
    const id = decodeURIComponent(new URL(route.request().url()).pathname.split('/')[3]);
    const measure = route.request().postDataJSON() as { id: string; target: number };
    backend.chosen.push({ project: id, ...measure });
    backend.brief = briefOf(backend.brief!.projects.map(project => project.id === id ? withMeasure(project, measure.id, measure.target) : project));
    return json(route, { project: id, ...measure });
  });
  return { boot, backend };
}

const title = (page: Page) => page.getByTestId('mobile-page-title');
const row = (page: Page, name: string) => page.getByTestId('projects-row').filter({ has: page.getByRole('heading', { name, exact: true }) });
const back = (page: Page) => page.getByTestId('mobile-page-back').tap();

test('a 120-character word fits the project stage heading at both phone widths', async ({ page }) => {
  await prepare(page);
  await load(page, '/#/m/project/PROJ-1/run');
  await expectFixedHeadingFits(title(page));
});

test('all projects do well: one sentence, the five stages and no warning', async ({ page }) => {
  const { boot } = await prepare(page, WELL);
  await load(page, '/#/m/projects');
  await expect(title(page)).toHaveText('Projects');
  await expect(page.getByText('All two do well.')).toBeVisible();
  await expect(page.getByTestId('projects-age')).toHaveText('Measured 4 minutes ago.');
  await expect(page.getByTestId('mobile-tab-projects')).toHaveAttribute('aria-current', 'page');
  await expect(page.getByTestId('mobile-tabs').locator('.m-tab')).toHaveText(['Today', 'Decide', 'Projects', 'Read', 'Team']);
  await expect(page.getByTestId('project-miss')).toHaveCount(0);
  await expect(page.getByTestId('projects-cycle').getByRole('link')).toHaveText([
    /Build\s*46\s*cards/, /Release\s*12\s*versions/, /Run\s*99\.9 %\s*answered/, /Use\s*–\s*not measured/, /Learn\s*–\s*not measured/,
  ]);
  await expect(row(page, 'Agent Studio')).toContainText('Done in one round: 71 %');
  await expect(row(page, 'Agent Studio').getByRole('img')).toHaveAccessibleName(
    'Successful. Build: fine, Release: fine, Run: fine, Use: not measured, Learn: not measured');
  await expectNoHorizontalOverflow(page, 'all well');
  expect(boardTraffic(boot)).toEqual([]);
  expect(boot.errors).toEqual([]);
});

test('a project misses its target: three taps lead to one number, its history and how it is measured', async ({ page }) => {
  const { boot } = await prepare(page);
  await load(page, '/#/m/projects');
  await expect(page.getByText('Three of five do well. Learning site needs a look. Notes is not measured yet.')).toBeVisible();
  await expect(page.getByTestId('project-miss')).toHaveText(/Learning site misses its target\s*Finished cards: 12, target 20\s*It has fallen for three weeks\./);
  await expect(page.getByTestId('projects-workspace')).toHaveText(['Agent Studio', 'Learning']);
  await expect(row(page, 'Learning site')).toContainText('Look at Build');
  await expect(row(page, 'Price list')).toContainText('No measure for success yet');
  await expect(row(page, 'Notes').getByRole('img')).toHaveAccessibleName(/^No measure for success\. Build: not measured/);

  // First tap: the project.
  await page.getByTestId('project-miss').getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/project\/PROJ-4$/);
  await expect(title(page)).toHaveText('Learning site');
  await expect(page.getByTestId('mobile-tabs')).toHaveCount(0);
  await expect(page.getByTestId('project-success')).toContainText('Not at the moment');
  await expect(page.getByTestId('project-success')).toContainText('Needs a look. Target: at least 20');
  await expect(page.getByTestId('project-measure')).toHaveCount(0);
  await expect(page.getByTestId('project-stage-build')).toContainText(/Build\s*Needs a look · Finished cards\s*12/);
  await expect(page.getByTestId('project-stage-use')).toContainText('Not measured');
  expect((await page.getByTestId('mobile-loop').boundingBox())!.width).toBe(72);
  await expect(page.getByTestId('project-goal')).toHaveText('A new version every day');

  // Second tap: the stage. Third tap: how the number is measured.
  await page.getByTestId('project-stage-build').getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/project\/PROJ-4\/build$/);
  await expect(title(page)).toHaveText('Does the work get done?');
  await expect(page.getByTestId('line-chart-reading')).toHaveText(/12\s*week to 28 Dec\s*Target 20/);
  await expect(page.getByTestId('line-chart-goal')).toHaveCount(1);
  await page.getByTestId('line-chart-week').first().tap();
  await expect(page.getByTestId('line-chart-reading')).toContainText(/18\s*week to 9 Nov/);
  await page.getByTestId('project-number-how').tap();
  await expect(page.getByTestId('project-number-sheet')).toContainText('Counts completed cards.');
  await page.goBack();
  await expect(page.getByTestId('project-number-sheet')).toHaveCount(0);

  for (const control of [page.getByTestId('project-number-how'), page.getByTestId('stage-tab-run'), page.getByTestId('stage-next'), page.getByTestId('line-chart-week').first()])
    expect((await control.boundingBox())!.height, 'a 48 px touch target').toBeGreaterThanOrEqual(48);
  await expectNoHorizontalOverflow(page, 'one stage');
  await back(page);
  await expect(title(page)).toHaveText('Learning site');
  await back(page);
  await expect(title(page)).toHaveText('Projects');
  expect(boot.errors).toEqual([]);
});

test('the stages follow each other, Build comes after Learn, and Back leads to the project', async ({ page }) => {
  const { boot } = await prepare(page);
  await load(page, '/#/m/project/PROJ-1');
  await page.getByTestId('project-stage-run').getByRole('link').tap();
  await expect(title(page)).toHaveText('Does it run?');
  await expect(page.getByTestId('project-number')).toHaveCount(2);
  await expect(page.getByTestId('project-number').nth(1)).toContainText('0.42 s');
  await page.getByTestId('stage-next').tap();
  await expect(title(page)).toHaveText('Do people use it?');
  await expect(page.getByTestId('stage-empty')).toHaveText(/Not measured\s*Nobody measures this stage yet\./);
  await page.getByTestId('stage-tab-learn').tap();
  await expect(page.getByTestId('stage-tab-learn')).toHaveAttribute('aria-current', 'page');
  await expect(page.getByTestId('stage-next')).toContainText('Does the work get done?');
  await page.getByTestId('stage-next').tap();
  await expect(page).toHaveURL(/#\/m\/project\/PROJ-1\/build$/);
  await back(page);
  await expect(page).toHaveURL(/#\/m\/project\/PROJ-1$/);
  await load(page, '/#/m/project/PROJ-5/release');
  await expect(page.getByTestId('stage-empty')).toContainText('The server could not read these numbers yet.');
  expect(boot.errors).toEqual([]);
});

test('one stage over all projects shows those that need a look first', async ({ page }) => {
  const { boot } = await prepare(page);
  await load(page, '/#/m/projects');
  await page.getByTestId('projects-stage-build').tap();
  await expect(page).toHaveURL(/#\/m\/projects\/build$/);
  await expect(title(page)).toHaveText('Does the work get done?');
  await expect(page.getByTestId('stage-total')).toHaveText(/60\s*cards finished in 7 days, all projects together/);
  await expect(page.getByTestId('stage-project').getByRole('heading')).toHaveText(['Learning site', 'Agent Studio', 'Product website', 'Price list', 'Notes']);
  await page.getByTestId('stage-project').first().getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/project\/PROJ-4\/build$/);
  await load(page, '/#/m/projects/learn');
  await expect(page.getByTestId('stage-total')).toContainText('Not measured');
  await back(page);
  await expect(page).toHaveURL(/#\/m\/projects$/);
  expect(boot.errors).toEqual([]);
});

test('a person with the right chooses a measure and sees it at once', async ({ page }) => {
  const { boot, backend } = await prepare(page);
  await load(page, '/#/m/project/PROJ-3');
  await expect(page.getByTestId('project-measure')).toContainText('Nobody has said yet what success means here');
  await expect(page.getByTestId('project-measure-option')).toHaveText([/^\s*Finished cards/, /^\s*Versions/, /^\s*Answers/]);
  await page.getByTestId('project-measure-option').first().tap();
  await expect(page.getByTestId('project-measure-sheet')).toContainText('Now: 2. When is the project successful?');
  await page.getByTestId('project-measure-save').tap();
  await expect(page.getByTestId('project-measure-message')).toHaveText('Please enter a number.');
  await page.getByTestId('project-measure-target').fill('5');
  backend.chooseStatus = 500;
  await page.getByTestId('project-measure-save').tap();
  await expect(page.getByTestId('project-measure-message')).toHaveText('The choice was not saved. Please try again.');
  backend.chooseStatus = 200;
  await page.getByTestId('project-measure-save').tap();
  await expect(page.getByTestId('project-measure-sheet')).toHaveCount(0);
  await expect(page.getByTestId('project-success')).toContainText('Not at the moment');
  await expect(page.getByTestId('project-success')).toContainText('Target: at least 5');
  await expect(page.getByTestId('project-measure')).toHaveCount(0);
  await expect(page.getByTestId('project-look')).toHaveText('Look at Build');

  // A wrong choice can be corrected, and the page still has the project below it in the history.
  await page.getByTestId('project-measure-change').tap();
  await page.getByTestId('project-measure-option').filter({ hasText: 'Answers' }).tap();
  await page.getByTestId('project-measure-target').fill('99,5');
  await page.getByTestId('project-measure-save').tap();
  await expect(page.getByTestId('project-success')).toContainText(/Yes\s*Answers/);
  expect(backend.chosen).toEqual([{ project: 'PROJ-3', id: 'finished-cards', target: 5 }, { project: 'PROJ-3', id: 'answers', target: 99.5 }]);
  await expect(page).toHaveURL(/#\/m\/project\/PROJ-3$/);
  expect(boot.errors).toEqual([]);
});

test('a person without the right sees no choice', async ({ page }) => {
  await prepare(page, [{ ...PRICES, canSetMeasure: undefined }]);
  await load(page, '/#/m/project/PROJ-3');
  await expect(page.getByTestId('project-measure')).toContainText('A person who may change the project settings can choose a number.');
  await expect(page.getByTestId('project-measure-option')).toHaveCount(0);
  await expect(page.getByTestId('project-measure-change')).toHaveCount(0);
});

test('nothing is measured: every place says so and no number is invented', async ({ page }) => {
  const { boot, backend } = await prepare(page, [projectOf('PROJ-9', 'New project', 'studio', {}, { canSetMeasure: true })]);
  backend.brief = { ...backend.brief!, measuredAt: null };
  backend.goals = [];
  await load(page, '/#/m/projects');
  await expect(page.getByText('Nothing is measured yet.')).toBeVisible();
  await expect(page.getByTestId('projects-age')).toHaveText('The first measurement is still to come.');
  await expect(page.getByTestId('projects-cycle').getByText('not measured')).toHaveCount(5);
  await row(page, 'New project').getByRole('link').tap();
  await expect(page.getByTestId('project-measure')).toContainText('You can choose a number as soon as the project has one.');
  await expect(page.locator('.m-row').getByText('Not measured', { exact: true })).toHaveCount(5);
  await expect(page.getByTestId('project-no-goal')).toBeVisible();
  expect(boot.errors).toEqual([]);
});

test('a project the person cannot read is in no list, and its address says so', async ({ page }) => {
  await prepare(page, WELL);
  await load(page, '/#/m/projects');
  await expect(page.getByTestId('projects-row')).toHaveCount(2);
  await load(page, '/#/m/project/PROJ-4');
  await expect(page.getByText('This project does not exist or you may not see it.')).toBeVisible();
  await load(page, '/#/m/project/PROJ-4/run');
  await expect(page.getByText('This project does not exist or you may not see it.')).toBeVisible();
  await back(page);
  await expect(page).toHaveURL(/#\/m\/project\/PROJ-4$/);
  await back(page);
  await expect(page).toHaveURL(/#\/m\/projects$/);
});

test('without a connection the saved copy shows with its age, and nothing can be chosen', async ({ page }) => {
  const { boot, backend } = await prepare(page);
  await load(page, '/#/m/project/PROJ-3');
  await expect(page.getByTestId('project-goal')).toHaveCount(1);
  backend.offline = true;
  await load(page, '/#/m/projects');
  await expect(page.getByTestId('mobile-state-line')).toHaveText('Offline. State from 09:00.');
  await expect(page.getByTestId('projects-row')).toHaveCount(5);
  await row(page, 'Price list').getByRole('link').tap();
  await expect(page.getByTestId('project-goal')).toHaveText('A new version every day');
  await page.getByTestId('project-measure-option').first().tap();
  await expect(page.getByTestId('project-measure-save')).toBeDisabled();
  await expect(page.getByTestId('project-measure-sheet')).toContainText('You are offline.');
  expect(boot.errors).toEqual([]);
});

test('an answer that fails or is refused offers no numbers and says why', async ({ page }) => {
  const { backend } = await prepare(page);
  backend.brief = null;
  await load(page, '/#/m/projects');
  await expect(page.getByTestId('mobile-state-error')).toBeVisible();
  backend.brief = briefOf(PROJECTS);
  await page.getByTestId('mobile-state-retry').tap();
  await expect(page.getByTestId('projects-row')).toHaveCount(5);
  backend.brief = null;
  backend.status = 403;
  await load(page, '/#/m/projects');
  await expect(page.getByText('You cannot see the numbers of the projects here.')).toBeVisible();
  await expect(page.getByTestId('projects-row')).toHaveCount(0);
  await load(page, '/#/m/today');
  await expect(page.getByTestId('today-operations')).toBeVisible();
  await expect(page.getByText('Your studio in numbers')).toHaveCount(0);
});

test('Today shows four numbers that lead to the stages, and the project that misses its target', async ({ page }) => {
  const { boot } = await prepare(page);
  await load(page, '/#/m/today');
  await expect(page.getByTestId('today-tile-build')).toHaveText(/Build\s*60\s*cards finished in 7 days/);
  await expect(page.getByTestId('today-tile-use')).toHaveText(/Use\s*Not measured/);
  await expect(page.getByTestId('project-miss')).toContainText('Learning site misses its target');
  await expectNoHorizontalOverflow(page, 'today');
  await page.getByTestId('today-tile-run').tap();
  await expect(page).toHaveURL(/#\/m\/projects\/run$/);
  await back(page);
  await expect(page).toHaveURL(/#\/m\/today$/);
  await page.getByTestId('project-miss').getByRole('link').tap();
  await expect(title(page)).toHaveText('Learning site');
  expect(boot.errors).toEqual([]);
});

test('the menu shows the stages as a line with names, and the device keeps it', async ({ page }) => {
  await prepare(page);
  await load(page, '/#/m/projects');
  await expect(page.getByTestId('mobile-loop-track')).toHaveCount(0);
  await page.getByTestId('mobile-menu-button').tap();
  await page.getByTestId('mobile-stages-line').tap();
  await page.keyboard.press('Escape');
  await expect(row(page, 'Agent Studio').getByTestId('mobile-loop-track')).toHaveText(/Build\s*Release\s*Run\s*Use\s*Learn/);
  await page.reload();
  await expect(page.getByTestId('mobile-loop-track')).toHaveCount(5);
  await expect(row(page, 'Agent Studio').getByRole('img')).toHaveAccessibleName(/^Successful\. Build: fine/);
  await page.getByTestId('projects-signs').tap();
  await expect(page.getByTestId('projects-signs-sheet').getByTestId('mobile-loop').locator('path')).toHaveCount(6);
});

test('the pages fit a phone of 360 px', async ({ page }) => {
  await prepare(page);
  await page.setViewportSize(PHONES[1]);
  for (const address of ['projects', 'projects/run', 'project/PROJ-4', 'project/PROJ-1/run', 'project/PROJ-3', 'today']) {
    await load(page, `/#/m/${address}`);
    await expect(title(page)).toBeVisible();
    await page.locator('.m-list').first().waitFor();
    await expectNoHorizontalOverflow(page, address);
  }
});

for (const theme of ['light', 'dark'] as const) {
  test(`screenshots of the new states in ${theme}`, async ({ page }) => {
    test.setTimeout(90_000);
    const { backend } = await prepare(page, PROJECTS, theme);
    const shot = async (name: string, address: string, ready: string) => {
      await load(page, `/#/m/${address}`);
      await page.getByTestId(ready).first().waitFor();
      await capture(page, `${name}-${theme}`);
    };
    const bottom = async (name: string) => {
      await page.getByTestId('mobile-scroll').evaluate(element => element.scrollTo(0, element.scrollHeight));
      await capture(page, `${name}-${theme}`);
    };
    await shot('projects', 'projects', 'projects-row');
    await bottom('projects-end');
    await page.getByTestId('projects-signs').tap();
    await page.getByTestId('projects-signs-sheet').waitFor();
    await capture(page, `signs-${theme}`);
    await shot('stage-all', 'projects/build', 'stage-project');
    await shot('project-misses', 'project/PROJ-4', 'project-goal');
    await bottom('project-misses-end');
    await shot('project-no-measure', 'project/PROJ-3', 'project-measure');
    await page.getByTestId('project-measure-option').first().tap();
    await page.getByTestId('project-measure-sheet').waitFor();
    await capture(page, `choose-target-${theme}`);
    backend.brief = briefOf(PROJECTS.map(project => ({ ...project, canSetMeasure: true })));
    await shot('project-well', 'project/PROJ-1', 'project-goal');
    await page.getByTestId('project-measure-change').tap();
    await page.getByTestId('project-measure-option').first().waitFor();
    await capture(page, `change-measure-${theme}`);
    backend.brief = briefOf(PROJECTS);
    await shot('stage-run', 'project/PROJ-1/run', 'project-number');
    await bottom('stage-run-end');
    await page.getByTestId('project-number-how').last().tap();
    await page.getByTestId('project-number-sheet').waitFor();
    await capture(page, `how-measured-${theme}`);
    await shot('stage-not-measured', 'project/PROJ-1/use', 'stage-empty');
    await shot('stage-misses', 'project/PROJ-4/build', 'project-number');
    await shot('project-unknown', 'project/PROJ-77', 'mobile-state-empty');
    await load(page, '/#/m/today');
    await page.getByTestId('project-miss').scrollIntoViewIfNeeded();
    await bottom('today-numbers');
    await page.evaluate(() => localStorage.setItem('atp.studio.mobile.stages', 'line'));
    await shot('projects-line', 'projects', 'mobile-loop-track');
    await shot('project-line', 'project/PROJ-4', 'mobile-loop-track');
    backend.offline = true;
    await shot('projects-offline', 'projects', 'projects-row');
    backend.offline = false;
    backend.brief = briefOf(WELL);
    await shot('projects-all-well', 'projects', 'projects-row');
    backend.brief = briefOf([NOTES]);
    await shot('projects-nothing-measured', 'projects', 'projects-row');
    await shot('project-nothing-measured', 'project/PROJ-5', 'project-measure');
  });
}
