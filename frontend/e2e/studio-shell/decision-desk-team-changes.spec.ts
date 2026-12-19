import { expect, test } from '@playwright/test';
import { common, openDesk } from '../fixtures/decision-desk';
import { captureDecisionSurface, detailedDecision, stubDecisionDetail } from '../fixtures/decision-record';
import { setTheme } from '../helpers/theme';

test('a team change is pinned until the owner opens it and can be undone from its detail', async ({ context, page }, testInfo) => {
  await common(context);
  await stubDecisionDetail(page, true);
  const member = detailedDecision.deciders[0];
  const change = {
    ...detailedDecision,
    question: 'Hire Quinn',
    options: [{ id: 'apply', label: 'Applied' }, { id: 'undo', label: 'Undo' }],
    choice: 'apply',
    timeline: [{
      atUtc: detailedDecision.timeline[0].atUtc, kind: 'team-change', deciders: [member],
      teamChange: { action: 'hire', before: { members: [] }, after: { members: ['prs_quinn'] }, weeklyCostChangeUsd: 1.25 },
    }],
  };
  const url = '**/api/decision-records/' + change.id;
  let pinned = true;
  await page.route('**/api/decision-records/team-changes', route => route.fulfill({ json: [
    { id: change.id, question: change.question, pinned, kind: 'team-change' },
  ] }));
  await page.route(url, route => route.fulfill({ json: change }));
  await page.route(url + '/seen', route => {
    expect(route.request().method()).toBe('POST');
    pinned = false;
    return route.fulfill({ status: 204 });
  });
  await page.route(url + '/override', route => {
    expect(route.request().postDataJSON()).toEqual({ choice: 'undo', expectedSteps: 1, reason: 'Coverage changed.' });
    return route.fulfill({ json: { ...change, choice: 'undo', status: 'overridden' } });
  });

  await openDesk(page, '/#/decision-desk');
  const pinnedList = page.getByRole('region', { name: 'Pinned team decisions' });
  await expect(pinnedList.getByText('Team change', { exact: true })).toBeVisible();
  await setTheme(page, 'light');
  await captureDecisionSurface(pinnedList, testInfo, 'team-changes-pinned.png');
  const seen = page.waitForResponse(response => response.url().endsWith('/seen') && response.status() === 204);
  await pinnedList.getByRole('link', { name: 'Hire Quinn' }).click();
  await seen;
  const detail = page.getByRole('region', { name: 'Team change', exact: true });
  await expect(detail).toContainText('1.25');
  await detail.getByText('Before and after').click();
  await expect(detail).toContainText('prs_quinn');
  await page.getByRole('textbox', { name: 'Reason', exact: true }).fill('Coverage changed.');
  await setTheme(page, 'dark');
  await captureDecisionSurface(page, testInfo, 'team-change-undo.png');
  await page.getByRole('button', { name: 'Undo change' }).click();
  await expect(page.getByText('Override saved.')).toBeVisible();

  await openDesk(page, '/#/decision-desk');
  await expect(pinnedList).toHaveCount(0);
  await page.getByTestId('studio-view-tab-log').click();
  await page.getByRole('button', { name: 'Team changes', exact: true }).click();
  await expect(page.getByRole('region', { name: 'Team changes', exact: true }).getByRole('link', { name: 'Hire Quinn' })).toBeVisible();
});
