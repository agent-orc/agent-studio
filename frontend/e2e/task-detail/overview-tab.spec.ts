import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { cardFigures, emptyCardFigures } from '../../src/app/features/task-detail/components/card-figures/testing/card-figures-fixtures';
import { unreviewedCardTeam } from '../../src/app/features/task-detail/components/card-team/testing/card-team-fixtures';
import { TASK_ID, TASK_REF } from '../helpers/delivery-tab-fixture';
import { mockOverviewTab, type OverviewFixture } from '../helpers/overview-tab-fixture';
import { dismissDevErrorDialog, setSettledTheme } from '../helpers/theme';

/** AGT-5867: Overview says what happens now and who has to act, and links six figures. Fully mocked. */
test.use({ timezoneId: 'UTC', reducedMotion: 'reduce' });
const evidence = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'overview');

async function open(page: Page, fixture: OverviewFixture = {}, width = 1440): Promise<string[]> {
  await page.clock.setFixedTime(new Date('2026-12-28T12:30:00Z'));
  const requests = await mockOverviewTab(page, fixture);
  await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
  await page.goto(`/#/tasks/${TASK_REF}/overview`, { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('card-now')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('card-figure-delivery')).not.toContainText('Loading');
  return requests;
}

async function capture(page: Page, name: string): Promise<void> {
  mkdirSync(evidence, { recursive: true });
  await page.waitForLoadState('networkidle');
  await page.screenshot({ path: join(evidence, `${name}.png`), animations: 'disabled' });
}

const headline = (page: Page) => page.getByTestId('card-now-headline');
const steps = (page: Page) => page.getByTestId('card-way').getByRole('listitem');

for (const [width, theme] of [[1440, 'light'], [390, 'light'], [1440, 'dark'], [390, 'dark']] as const) {
  test(`shows the decision, the way and six figures at ${width} px in ${theme}`, async ({ page }) => {
    await open(page, {}, width);
    await setSettledTheme(page, theme);
    await expect(headline(page)).toHaveText('You decide: accept or send back');
    await expect(page.getByTestId('task-state')).toHaveAccessibleName(/You decide: accept or send back/);
    await expect(page.getByTestId('card-now-since')).toHaveText('Since 28 Dec, 11:58, 32m');
    await expect(steps(page)).toHaveText([/Brief, done/, /Build, done/, /Review, done/, /Merge, done.*28 Dec, 11:58/, /Accept, now.*You/, /Live, not yet.*With the next deploy/]);
    await expect(page.getByTestId('card-figures').getByRole('link')).toHaveText([/Code.*85 files/, /Tests.*30 new tests/, /Test coverage.*82 %/,
      /Delivery.*On develop/, /Cost.*\$11\.82/, /Time.*15h 18m/]);

    const [now, first, second, third] = await Promise.all(['card-now', 'card-figure-code', 'card-figure-tests', 'card-figure-coverage']
      .map(async id => (await page.getByTestId(id).boundingBox())!));
    expect(first.y).toBeGreaterThan(now.y + now.height);
    expect(first.y).toBeCloseTo(second.y, 0);
    const last = width === 390 ? second : third;
    expect(Math.abs(first.x - now.x) + Math.abs(last.x + last.width - now.x - now.width)).toBeLessThan(2);
    if (width === 390) expect(third.y).toBeGreaterThan(first.y);
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBe(0);
    for (const id of ['detail-panes', 'card-now', 'card-figure-delivery'])
      expect(await page.getByTestId(id).evaluate(element => element.scrollWidth - element.clientWidth), id).toBeLessThanOrEqual(0);
    await capture(page, `after-${width}-${theme}`);
    if (width === 390) {
      await page.getByTestId('card-figures').evaluate(element => element.scrollIntoView());
      await capture(page, `after-figures-${width}-${theme}`);
    }
  });
}

test('asks for the figures once and for no diff and no log', async ({ page }) => {
  const requests = await open(page);
  await page.waitForLoadState('networkidle');
  for (const read of ['/figures', '/team']) expect(requests.filter(path => path.endsWith(read)), read).toHaveLength(1);
  expect(requests.filter(path => /diff|output|log|\/tests$|details\/delivery/.test(path))).toEqual([]);
});

test('accepts the card with the action of the head', async ({ page }) => {
  await open(page);
  let moved: unknown = null;
  await page.route(new RegExp(`/tasks/${TASK_ID}/(?:state|move)(?:\\?|$)`), route => {
    moved = route.request().postDataJSON();
    return route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
  });
  await page.getByTestId('human-review-accept').click();
  await expect.poll(() => moved).toMatchObject({ targetState: '6-completed' });
});

test('sends the card back with a text, and keeps the text when the server refuses', async ({ page }) => {
  let refuse = true;
  const notes: unknown[] = [];
  const message = 'The gate isolates this card. Wait until it is done.';
  await open(page, { decision: request => {
    notes.push(request.postDataJSON());
    return refuse ? { status: 409, body: { error: 'batch-isolation', message } } : { status: 200, body: { decision: 'send-back', state: '2-ready' } };
  } });
  await page.getByTestId('human-review-send-back-open').click();
  const field = page.getByLabel('What should change?');
  await field.fill('Use the quiet tone.');
  await capture(page, 'send-back-1440-light');
  await page.getByRole('button', { name: 'Send back to the agent' }).click();
  await expect(page.getByTestId('human-review-error')).toHaveText(message);
  await expect(field).toHaveValue('Use the quiet tone.');
  refuse = false;
  await page.getByRole('button', { name: 'Send back to the agent' }).click();
  await expect(page.getByTestId('human-review-send-back-form')).toHaveCount(0);
  expect(notes).toEqual([{ note: 'Use the quiet tone.' }, { note: 'Use the quiet tone.' }]);
});

test('holds Accept and shows why while the gate is red', async ({ page }) => {
  await open(page, { info: { integration: { status: 'pending', integrationBranch: 'develop', reason: 'The gate is red.' } },
    figures: cardFigures({ delivery: { ...cardFigures().delivery, state: 'delivered' } }) });
  await expect(page.getByTestId('human-review-accept')).toBeDisabled();
  await expect(page.getByTestId('card-now-held')).not.toBeEmpty();
  await expect(page.getByTestId('card-way-merge')).toHaveAttribute('aria-current', 'step');
  await capture(page, 'held-1440-light');
});

for (const id of ['code', 'tests', 'coverage', 'delivery', 'cost', 'time'] as const) {
  test(`the tile ${id} opens its tab`, async ({ page }) => {
    await open(page);
    const pane = { code: 'code', tests: 'tests', coverage: 'tests', delivery: 'delivery', cost: 'cost', time: 'activity' }[id];
    await page.getByTestId(`card-figure-${id}`).click();
    await expect(page).toHaveURL(new RegExp(`/tasks/${TASK_REF}/${pane}`));
    await expect(page.getByTestId(`task-pane-tab-${pane}`)).toHaveAttribute('aria-selected', 'true');
  });
}

test('a card before its first run says what it waits for and why it has no figures', async ({ page }) => {
  await open(page, { info: { state: '2-ready', commit: null, commits: [], integration: null }, team: unreviewedCardTeam(),
    figures: { ...emptyCardFigures(), time: { seconds: 1920, open: true, totals: [{ phase: 'waiting', seconds: 1920 }] } } });
  await expect(headline(page)).toHaveText('Waits for a free place');
  await expect(page.getByTestId('card-now-run')).toBeEnabled();
  await expect(page.getByTestId('card-way-build')).toHaveAttribute('aria-current', 'step');
  await expect(page.getByTestId('card-figure-delivery')).toContainText('Nothing delivered yet');
  await capture(page, 'ready-1440-light');
});

test('a running card can be stopped', async ({ page }) => {
  await open(page, { info: { state: '3-progress', execution: { status: 'running', startedAt: '2026-12-28T12:10:00Z', cliType: 'claude', model: 'claude-opus-5-6' } } });
  await expect(headline(page)).toHaveText('The agent works');
  await expect(page.getByTestId('card-now-stop')).toBeEnabled();
  await expect(page.getByTestId('card-way-build')).toContainText('Agent');
  await capture(page, 'running-1440-light');
});

test('a document and a project without deploys have no step Live', async ({ page }) => {
  const delivery = { ...cardFigures().delivery, deploys: false };
  await open(page, { info: { state: '6-completed', mode: 'concept' }, figures: cardFigures({ delivery: { ...delivery, document: true } }) });
  await expect(headline(page)).toHaveText('Accepted');
  await expect(steps(page)).toHaveCount(5);
});

test('an escalated card shows its steps inside the panel', async ({ page }) => {
  await open(page, { info: { state: '5e-escalated', parkedBlocker: { lane: '5e-escalated', blockerType: 'agent-needs-input', conditionKind: 'manual',
    conditionDescription: 'The key is stored in the secret store.', reason: 'The key for the mail service is missing.', parkedAt: '2026-12-28T08:00:00Z',
    requiresDecisionCard: false, decision: null } } });
  await expect(headline(page)).toHaveText('Stopped: Agent needs input');
  await expect(page.getByTestId('card-now').getByTestId('escalation-summary')).toBeVisible();
  await capture(page, 'escalated-1440-light');
});
