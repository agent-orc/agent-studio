import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import type { CardTeamView } from '../../src/app/models/card-team.model';
import type { CardPicturesView } from '../../src/app/features/task-detail/components/card-pictures/card-picture';
import { cardTeam, oldCardTeam, resolvedCardTeam, reviewRound, unreviewedCardTeam } from '../../src/app/features/task-detail/components/card-team/testing/card-team-fixtures';
import { CARD, installCardChat } from '../helpers/card-chat-fixture';
import { json, TASK_ID, TASK_REF } from '../helpers/delivery-tab-fixture';
import { mockOverviewTab, type OverviewFixture } from '../helpers/overview-tab-fixture';
import { dismissDevErrorDialog, setSettledTheme } from '../helpers/theme';

/** AGT-5870: what the team says, what proves each condition, and the same states on every tab. Fully mocked. */
test.use({ timezoneId: 'UTC', reducedMotion: 'reduce' });
const evidence = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'team');
const STATES = ['Proven', 'Proven', 'In part', 'Proven'];

async function open(page: Page, pane: string, fixture: OverviewFixture = {}, width = 1440): Promise<void> {
  await page.clock.setFixedTime(new Date('2026-12-28T12:30:00Z'));
  await mockOverviewTab(page, fixture);
  await page.setViewportSize({ width, height: 1600 });
  const api = `**/api/tasks/${TASK_ID}`;
  const conditions = cardTeam().conditions.items;
  await page.route(`${api}/short-brief**`, route => json(route, { brief: { goal: 'The runner keeps its lease when its host restarts.',
    built: ['The lease is stored on the host.', 'The page names the host.'], accepted: conditions.map(item => item.text), leftOut: [], source: 'brief',
    writtenAt: '2026-12-28T05:00:00Z' }, changed: false, waiting: false, canRequest: false, gaveUp: false }));
  await page.route(`${api}/pictures?**`, route => json(route, { scenes: [['lease-page', 'Lease page'], ['other', 'Another page']]
    .map(([id, title]) => ({ id, title, description: null, pictures: [{ path: `results/${id}.png`, url: `/fixture/${id}.svg`, stage: 'after',
      device: 'desktop', viewWidth: 1440, theme: 'light', width: 640, height: 400, sizeBytes: 9_000, seen: 'yes', takenAt: '2026-12-28T11:00:00Z',
      attempt: 1, source: 'mocked', marks: [] }] })) } satisfies CardPicturesView));
  await page.route('**/fixture/*.svg', route => route.fulfill({ contentType: 'image/svg+xml',
    body: '<svg xmlns="http://www.w3.org/2000/svg" width="640" height="400"><rect width="640" height="400" fill="#dbe7f5"/></svg>' }));
  await page.goto(`/#/tasks/${TASK_REF}/${pane}`, { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId(`task-pane-tab-${pane}`)).toHaveAttribute('aria-selected', 'true', { timeout: 30_000 });
}

async function capture(page: Page, name: string): Promise<void> {
  mkdirSync(evidence, { recursive: true });
  await page.waitForLoadState('networkidle');
  await page.screenshot({ path: join(evidence, `${name}.png`), animations: 'disabled' });
}

const states = (page: Page, panel: string) => page.getByTestId(panel).getByTestId('condition-state');

for (const [width, theme] of [[1440, 'light'], [390, 'light'], [1440, 'dark'], [390, 'dark']] as const) {
  test(`shows statements, checks and the last round at ${width} px in ${theme}`, async ({ page }) => {
    await open(page, 'team', {}, width);
    await setSettledTheme(page, theme);
    await expect(page.getByTestId('task-pane-tab-team')).toHaveAccessibleName(/4/);
    await expect(page.getByTestId('card-statements-note')).toHaveText('3 fit, 1 with an objection');
    await expect(page.getByTestId('card-statements').getByTestId('card-statement-state')).toHaveText(['Fits, one objection', 'Fits', 'Fits', 'Fits']);
    await expect(page.getByTestId('card-statement-quality-lead')).toContainText('Source: Review round 3, Requirements and Look, 28 Dec, 11:20');
    await expect(page.getByTestId('review-check-requirements').getByRole('img')).toHaveCount(3);
    await expect(page.getByTestId('review-round')).toContainText('Round 3 in words');
    await expect(page.getByTestId('review-round-3')).toBeInViewport({ ratio: 1 });

    const panels = await Promise.all(['card-statements', 'review-checks', 'review-round'].map(async id => (await page.getByTestId(id).boundingBox())!));
    for (const [index, panel] of panels.entries()) {
      expect(Math.abs(panel.x - panels[0].x) + Math.abs(panel.width - panels[0].width)).toBeLessThan(1);
      if (index) expect(panel.y - panels[index - 1].y - panels[index - 1].height).toBeCloseTo(16, 0);
    }
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBe(0);
    await capture(page, `after-team-${width}-${theme}`);
  });

  test(`shows the team and the conditions on Overview at ${width} px in ${theme}`, async ({ page }) => {
    await open(page, 'overview', {}, width);
    await setSettledTheme(page, theme);
    await expect(page.getByTestId('team-says').getByTestId('card-statement-state')).toHaveText(['Fits, one objection', 'Fits', 'Fits', 'Fits']);
    await expect(page.getByTestId('team-says-recommendation')).toHaveText('Riley recommends: Accept');
    await expect(page.getByTestId('accepted-when-note')).toHaveText('3 of 4 proven');
    await expect(states(page, 'accepted-when')).toHaveText(STATES);
    await expect(page.getByTestId('condition-objection-3')).toContainText('The test covers a restart during a build, not during a review.');
    await capture(page, `after-overview-${width}-${theme}`);
    if (width === 390) {
      await page.getByTestId('team-says').evaluate(element => element.scrollIntoView());
      await capture(page, `after-overview-team-${width}-${theme}`);
    }
  });
}

test('a click on a round shows it in words, and six rounds stand until all are asked for', async ({ page }) => {
  const rounds = [...Array.from({ length: 5 }, (_, index) => reviewRound(index + 1)),
    ...cardTeam().rounds.map((round, index) => ({ ...round, number: index + 6, attemptId: `rev_late_${index}` }))];
  await open(page, 'team', { team: cardTeam({ rounds }) });
  await expect(page.getByTestId('review-checks').getByRole('columnheader')).toHaveCount(7);
  await page.getByTestId('review-round-6').click();
  await expect(page.getByTestId('review-round')).toContainText('The lease is lost when the host restarts.');
  await page.getByTestId('review-checks-all').click();
  await expect(page.getByTestId('review-checks').getByRole('columnheader')).toHaveCount(9);
});

test('an answered objection stands beside the words of the review on Overview and Team', async ({ page }) => {
  let team: CardTeamView = cardTeam();
  let sent: unknown = null;
  await open(page, 'overview', { team: () => team });
  await page.route(`**/api/tasks/${TASK_ID}/conditions/check**`, route => {
    sent = route.request().postDataJSON();
    team = resolvedCardTeam();
    return json(route, team.conditions);
  });
  await page.getByTestId('condition-check-open').click();
  await page.getByLabel('Why is the condition met?').fill('Seen on the test host: the review went on after the restart.');
  await capture(page, 'answer-1440-light');
  await page.getByTestId('condition-check-save').click();
  const box = page.getByTestId('condition-objection-3');
  for (const pane of ['overview', 'team'] as const) {
    await page.getByTestId(`task-pane-tab-${pane}`).click();
    await expect(box).toContainText('Objection, checked again');
    await expect(box).toContainText('In part: The test covers a restart during a build, not during a review.');
    await expect(page.getByTestId('condition-check')).toHaveText('Sam, 28 Dec, 12:10: Seen on the test host: the review went on after the restart.');
    await box.scrollIntoViewIfNeeded();
    await capture(page, `resolved-${pane}-1440-light`);
  }
  await expect(page.getByTestId('card-statements-note')).toHaveText('4 fit');
  expect(sent).toEqual({ attemptId: 'rev_3', number: 3, reason: 'Seen on the test host: the review went on after the restart.' });
});

for (const [width, theme] of [[1440, 'light'], [390, 'light'], [1440, 'dark']] as const)
  test(`Brief, Tests and Pictures show the same states at ${width} px in ${theme}`, async ({ page }) => {
    await open(page, 'tests', {}, width);
    await setSettledTheme(page, theme);
    await expect(states(page, 'condition-proofs')).toHaveText(STATES);
    await expect(page.getByTestId('condition-proof-2')).toContainText('results/lease-page.png');
    await expect(states(page, 'condition-proofs').first()).toBeInViewport({ ratio: 1 });
    await capture(page, `after-tests-${width}-${theme}`);
    await page.getByTestId('task-pane-tab-brief').click();
    await expect(states(page, 'short-brief-accepted')).toHaveText(STATES);
    await capture(page, `after-brief-${width}-${theme}`);
    await page.getByTestId('task-pane-tab-pictures').click();
    await expect(page.getByTestId('picture-proves')).toHaveText('The page names the host that holds the lease.');
    await capture(page, `after-pictures-${width}-${theme}`);
    await page.getByTestId('picture-scene').nth(1).click();
    await expect(page.getByTestId('picture-proves')).toHaveCount(0);
  });

test('an old card says "Not recorded" and a new card waits', async ({ page }) => {
  let team = oldCardTeam();
  await open(page, 'overview', { team: () => team });
  await expect(states(page, 'accepted-when')).toHaveText(Array(4).fill('Not recorded'));
  await expect(page.getByTestId('condition-check-open')).toHaveCount(0);
  team = unreviewedCardTeam();
  await page.reload();
  await expect(page.getByTestId('accepted-when-note')).toHaveText('No review has checked them yet', { timeout: 30_000 });
  await page.getByTestId('task-pane-tab-team').click();
  await expect(page.getByTestId('card-statements-note')).toHaveText('4 wait');
  await expect(page.getByTestId('review-checks-empty')).toBeVisible();
  await capture(page, 'unreviewed-team-1440-light');
});

test('the chat begins with the objection and the review lead, and "Ask" addresses a member', async ({ page }) => {
  const calls = await installCardChat(page, { statements: cardTeam() });
  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.goto(`/#/tasks/${CARD.key}/team`, { waitUntil: 'domcontentloaded' });
  await dismissDevErrorDialog(page);
  await expect(page.getByTestId('card-statement-cost-controller')).toBeVisible({ timeout: 30_000 });
  await page.getByTestId('card-statement-cost-controller').getByRole('button', { name: 'Ask Cora' }).click();
  await expect(page.getByTestId('card-chat-recipient-name')).toHaveText('Cora, Cost controller');
  const opening = page.getByTestId('card-chat-opening');
  await expect(opening.getByRole('listitem')).toHaveCount(2);
  await expect(opening.getByTestId('card-statement-state')).toHaveText(['Fits, one objection', 'Fits']);
  await opening.getByTestId('card-chat-opening-more').first().click();
  await expect(opening).toContainText('The test covers a restart during a build, not during a review.');
  await capture(page, 'chat-1440-light');
  expect(calls.sent).toEqual([]);
});
