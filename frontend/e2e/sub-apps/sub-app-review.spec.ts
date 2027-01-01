import { expect, test, type Page } from '@playwright/test';
import { mockBackend, setTheme } from '../helpers/mobile-phone';

const title = 'Should Studio keep Morning round?';
const item = {
  occurrenceId: 'sub-app-review|morning-round|2027-01-24', subjectKind: 'sub-app', subjectKey: 'morning-round',
  title, shortText: 'Morning round has been on trial since 27 December 2026.',
  waitingSince: '2027-01-24T00:00:00Z', choices: 3, group: 'questions',
};
const unavailable = { state: 'unavailable' };
const detail = {
  ...item, revision: item.occurrenceId, question: title, owner: { label: 'Morning round', href: '/#/apps/morning-round' },
  requester: { state: 'known', value: 'Chief of staff' }, whyNow: 'The experiment has reached its review date.',
  noAnswerOutcome: { state: 'known', value: 'The page stays available and the question stays open.' },
  whatWaits: { state: 'known', value: [] }, recommendation: unavailable, recordedChoice: unavailable, evidence: [],
  permittedActions: [{ id: 'review-sub-app' }],
  options: [
    { id: 'adopt', label: 'Adopt', consequences: 'Create a Backlog card to make this page permanent.' },
    { id: 'extend', label: 'Extend by four weeks', consequences: 'Keep the page and review it on 21 February 2027.' },
    { id: 'remove', label: 'Remove', consequences: 'Create a Backlog card to delete the page, its entry and its documentation.' },
  ],
};

async function review(page: Page): Promise<void> {
  let extended = false;
  await page.clock.install({ time: new Date('2027-01-24T08:30:00Z') });
  await page.route('**/api/operator/attention/brief', route => route.fulfill({ json: {
    counts: { questions: extended ? 0 : 1, accept: 0, stuck: 0 }, items: extended ? [] : [item], unread: 0,
  } }));
  await page.route('**/api/operator/attention/detail', route => {
    expect(route.request().postDataJSON()).toMatchObject({ occurrenceId: item.occurrenceId, subjectKey: item.subjectKey, view: 'brief' });
    return route.fulfill({ json: detail });
  });
  await page.route('**/api/operator/attention/sub-app-review', route => {
    expect(route.request().postDataJSON()).toEqual({ occurrenceId: item.occurrenceId, choice: 'extend', comment: null });
    extended = true;
    return route.fulfill({ json: { choice: 'extend', reviewOn: '2027-02-21' } });
  });
  await page.route('**/api/operator/sub-apps/reviews', route =>
    route.fulfill({ json: { 'morning-round': extended ? '2027-02-21' : '2027-01-24' } }));
}

for (const width of [1440, 390]) {
  for (const theme of ['light', 'dark'] as const) {
    test(`review of Morning round at ${width} in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      const boot = await mockBackend(page);
      await setTheme(page, theme);
      await review(page);
      async function capture(view: string): Promise<void> {
        expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(0);
        await page.screenshot({ path: `${process.env.JOB_RESULTS_DIR ?? 'test-results'}/${view}/after-${width}-${theme}.png`, animations: 'disabled' });
      }

      await page.goto('/#/m/decide');
      await expect(page.getByTestId('mobile-root')).toBeVisible();
      await expect(page.getByTestId('decide-item')).toHaveCount(1);
      await capture('decide');
      await page.getByTestId('decide-item').getByRole('link').click();
      await expect(page.getByTestId('decide-title')).toHaveText(title);
      for (const option of detail.options) {
        await expect(page.getByTestId('decide-option-' + option.id)).toContainText(option.consequences);
      }
      await page.getByTestId('decide-option-extend').click();
      await expect(page.getByTestId('decide-option-extend')).toHaveAttribute('aria-checked', 'true');
      await expect(page.getByTestId('decide-answer')).toBeEnabled();
      await capture('review');
      await page.getByTestId('decide-answer').click();
      await expect(page.getByTestId('mobile-undo')).toBeVisible();
      await page.clock.fastForward(5100);
      await expect(page.getByTestId('decide-done-answer')).toHaveText('Extend by four weeks');
      await page.getByTestId('decide-next').click();
      await expect(page.getByTestId('decide-item')).toHaveCount(0);
      await page.route('**/api/v1/workspaces', route => route.fulfill({ json: [] }));
      await page.goto('/#/apps/morning-round');
      await page.reload();
      await expect(page.getByTestId('sub-app-state')).toBeAttached();
      await expect(page.getByTestId('sub-app-name')).toBeVisible();
      if (width > 840) {
        await page.getByTestId('sub-app-state').hover();
        await expect(page.getByText(/Review on 21 February 2027/).first()).toBeVisible();
      } else {
        await page.getByTestId('sub-app-studio-options').click();
        await expect(page.getByText('Review on 21 February 2027', { exact: true })).toBeVisible();
      }
      await capture('morning-round');
      expect(boot.errors).toEqual([]);
    });
  }
}
